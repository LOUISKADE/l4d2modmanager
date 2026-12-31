using System.Text;

namespace L4D2Mods.Infrastructure.Vpk;

/// <summary>流式 VPK 写入条目（不把大文件正文常驻内存，供大体积补丁与 VPK 智能合包引擎复用）。</summary>
public sealed record VpkStreamingSource
{
    public required string EntryPath { get; init; }
    public required uint Length { get; init; }
    public uint? KnownCrc32 { get; init; }
    public required Func<Stream> OpenRead { get; init; }
}

/// <summary>
/// 纯 C#、零外部工具依赖的 Source Engine VPK v1 写入器。
/// 支持内存小包与流式大包写入（所有条目内嵌于单文件，ArchiveIndex = 0x7FFF），并严格防 4 GiB 偏移溢出。
/// </summary>
public static class VpkPatchWriter
{
    private const uint VpkSignature = 0x55AA1234;
    private const uint VpkVersion1 = 1;
    private const ushort EmbeddedArchiveIndex = 0x7FFF;
    private const ushort EntryTerminator = 0xFFFF;

    private static readonly uint[] CrcTable = BuildCrc32Table();

    private static string NormalizeEntryPath(string path)
    {
        if (path.Contains('\0')) throw new InvalidDataException("VPK 条目路径不能包含 NUL 字符。");
        var normalized = path.Replace('\\', '/').TrimStart('/');
        // VPK 用空串结束目录，写入空文件名会让后续条目全部不可见。
        if (normalized.AsSpan(normalized.LastIndexOf('/') + 1).IsWhiteSpace())
            throw new InvalidDataException($"VPK 条目缺少文件名：{path}");
        return normalized;
    }

    public static void WriteVpk1(string outputPath, IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var sources = new List<VpkStreamingSource>(files.Count);
        foreach (var (path, bytes) in files)
        {
            sources.Add(new VpkStreamingSource
            {
                EntryPath = path,
                Length = (uint)bytes.Length,
                OpenRead = () => new MemoryStream(bytes, writable: false),
            });
        }
        WriteVpk1Streaming(outputPath, sources);
    }

    /// <summary>
    /// 流式写入单卷 VPK v1：只按 80 KB 缓冲拷贝数据区，内存占用 O(目录大小)，支持数百 MB 合包且严守 4 GiB 上限。
    /// </summary>
    public static void WriteVpk1Streaming(
        string outputPath,
        IReadOnlyList<VpkStreamingSource> sources,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            throw new InvalidOperationException("无法写入空 VPK 文件。");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tree = new SortedDictionary<string, SortedDictionary<string, List<(string Name, VpkStreamingSource Source)>>>(StringComparer.Ordinal);
        foreach (var src in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var norm = NormalizeEntryPath(src.EntryPath);
            if (!paths.Add(norm)) throw new InvalidDataException($"VPK 条目路径重复：{norm}");

            var lastSlash = norm.LastIndexOf('/');
            var dir = lastSlash > 0 ? norm[..lastSlash] : " ";
            var fileName = lastSlash >= 0 ? norm[(lastSlash + 1)..] : norm;

            var lastDot = fileName.LastIndexOf('.');
            string nameNoExt;
            string ext;
            if (lastDot > 0 && lastDot < fileName.Length - 1)
            {
                nameNoExt = fileName[..lastDot];
                ext = fileName[(lastDot + 1)..];
            }
            else
            {
                nameNoExt = fileName;
                ext = " ";
            }

            if (!tree.TryGetValue(ext, out var dirMap))
            {
                dirMap = new SortedDictionary<string, List<(string, VpkStreamingSource)>>(StringComparer.Ordinal);
                tree[ext] = dirMap;
            }

            if (!dirMap.TryGetValue(dir, out var list))
            {
                list = new List<(string, VpkStreamingSource)>();
                dirMap[dir] = list;
            }

            list.Add((nameNoExt, src));
        }

        using var treeStream = new MemoryStream();
        using var treeWriter = new BinaryWriter(treeStream, Encoding.UTF8, leaveOpen: true);
        var orderedSources = new List<(VpkStreamingSource Source, long CrcOffset)>(sources.Count);
        ulong currentOffset = 0;

        foreach (var (ext, dirMap) in tree)
        {
            WriteCString(treeWriter, ext);
            foreach (var (dir, entries) in dirMap)
            {
                WriteCString(treeWriter, dir);
                foreach (var (name, src) in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (currentOffset > uint.MaxValue || currentOffset + src.Length > uint.MaxValue)
                    {
                        throw new InvalidOperationException("单卷 VPK v1 数据区超过 4 GiB 上限，请拆分合包。");
                    }

                    WriteCString(treeWriter, name);
                    orderedSources.Add((src, treeStream.Position));
                    treeWriter.Write(0u); // 写入数据时计算实际 CRC，并回填此处。
                    treeWriter.Write((ushort)0);
                    treeWriter.Write(EmbeddedArchiveIndex);
                    treeWriter.Write((uint)currentOffset);
                    treeWriter.Write(src.Length);
                    treeWriter.Write(EntryTerminator);

                    currentOffset += src.Length;
                }

                treeWriter.Write((byte)0);
            }

            treeWriter.Write((byte)0);
        }

        treeWriter.Write((byte)0);
        treeWriter.Flush();

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempPath = outputPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var copyBuf = new byte[81920];
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
            {
                // 在临时文件中预留目录区。每个数据流只打开一次，全部校验通过后再写回目录。
                const int headerSize = 3 * sizeof(uint);
                fs.Position = headerSize + treeStream.Length;
                foreach (var (src, crcOffset) in orderedSources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var input = src.OpenRead();
                    uint crc = uint.MaxValue;
                    long remaining = src.Length;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var toRead = (int)Math.Min(copyBuf.Length, remaining);
                        var read = input.Read(copyBuf, 0, toRead);
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"流式写入 VPK 条目 {src.EntryPath} 提前结束（还缺 {remaining} 字节）。");
                        }

                        foreach (var value in copyBuf.AsSpan(0, read))
                            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
                        fs.Write(copyBuf, 0, read);
                        remaining -= read;
                    }
                    if (src.KnownCrc32 is uint expected && expected != ~crc)
                        throw new InvalidDataException($"VPK 条目 {src.EntryPath} 的 CRC32 与来源记录不符。");
                    treeStream.Position = crcOffset;
                    treeWriter.Write(~crc);
                }

                fs.Position = 0;
                using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
                bw.Write(VpkSignature);
                bw.Write(VpkVersion1);
                bw.Write((uint)treeStream.Length);
                treeStream.WriteTo(fs);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, outputPath, overwrite);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }

            throw;
        }
    }

    private static void WriteCString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes);
        writer.Write((byte)0);
    }

    private static uint[] BuildCrc32Table()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
            {
                c = (c & 1) != 0 ? (poly ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }
}
