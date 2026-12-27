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

    public static void WriteVpk1(string outputPath, IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            throw new InvalidOperationException("无法写入空 VPK 补丁。");
        }

        // 按 Source VPK 目录树规范分组：Extension -> Directory -> (FileNameWithoutExt, Data)
        var tree = new SortedDictionary<string, SortedDictionary<string, List<(string Name, byte[] Data)>>>(StringComparer.Ordinal);

        foreach (var (rawPath, data) in files)
        {
            var norm = rawPath.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(norm)) continue;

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
                dirMap = new SortedDictionary<string, List<(string, byte[])>>(StringComparer.Ordinal);
                tree[ext] = dirMap;
            }

            if (!dirMap.TryGetValue(dir, out var list))
            {
                list = new List<(string, byte[])>();
                dirMap[dir] = list;
            }

            list.Add((nameNoExt, data));
        }

        // 1) 构建目录树字节并记录数据区顺序（防 4 GiB uint32 偏移溢出）
        using var treeStream = new MemoryStream();
        using var treeWriter = new BinaryWriter(treeStream, Encoding.UTF8, leaveOpen: true);
        var dataBlocks = new List<byte[]>();
        ulong currentOffset = 0;

        foreach (var (ext, dirMap) in tree)
        {
            WriteCString(treeWriter, ext);

            foreach (var (dir, entries) in dirMap)
            {
                WriteCString(treeWriter, dir);

                foreach (var (name, data) in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    if (currentOffset > uint.MaxValue || currentOffset + (ulong)data.Length > uint.MaxValue)
                    {
                        throw new InvalidOperationException("单卷 VPK v1 数据区超过 4 GiB 上限，请拆分合包或减少条目。");
                    }

                    WriteCString(treeWriter, name);

                    var crc = ComputeCrc32(data);
                    treeWriter.Write(crc);                      // uint32 CRC
                    treeWriter.Write((ushort)0);                // uint16 PreloadBytes
                    treeWriter.Write(EmbeddedArchiveIndex);     // uint16 ArchiveIndex (0x7FFF = embedded)
                    treeWriter.Write((uint)currentOffset);      // uint32 EntryOffset
                    treeWriter.Write((uint)data.Length);        // uint32 EntryLength
                    treeWriter.Write(EntryTerminator);          // uint16 Terminator (0xFFFF)

                    dataBlocks.Add(data);
                    currentOffset += (ulong)data.Length;
                }

                treeWriter.Write((byte)0); // 结束当前目录
            }

            treeWriter.Write((byte)0); // 结束当前扩展名
        }

        treeWriter.Write((byte)0); // 结束整棵目录树
        treeWriter.Flush();

        var treeBytes = treeStream.ToArray();

        // 2) 原子写入：先写临时文件，校验后再重命名
        var parentDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempPath = outputPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(VpkSignature);
                bw.Write(VpkVersion1);
                bw.Write((uint)treeBytes.Length);
                bw.Write(treeBytes);

                foreach (var block in dataBlocks)
                {
                    bw.Write(block);
                }
            }

            File.Move(tempPath, outputPath, overwrite: true);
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

        var tree = new SortedDictionary<string, SortedDictionary<string, List<(string Name, VpkStreamingSource Source)>>>(StringComparer.Ordinal);
        foreach (var src in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var norm = src.EntryPath.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(norm)) continue;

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
        var orderedSources = new List<VpkStreamingSource>(sources.Count);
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

                    uint crc;
                    if (src.KnownCrc32.HasValue)
                    {
                        crc = src.KnownCrc32.Value;
                    }
                    else
                    {
                        using var crcStream = src.OpenRead();
                        crc = ComputeCrc32(crcStream);
                    }

                    WriteCString(treeWriter, name);
                    treeWriter.Write(crc);
                    treeWriter.Write((ushort)0);
                    treeWriter.Write(EmbeddedArchiveIndex);
                    treeWriter.Write((uint)currentOffset);
                    treeWriter.Write(src.Length);
                    treeWriter.Write(EntryTerminator);

                    orderedSources.Add(src);
                    currentOffset += src.Length;
                }

                treeWriter.Write((byte)0);
            }

            treeWriter.Write((byte)0);
        }

        treeWriter.Write((byte)0);
        treeWriter.Flush();
        var treeBytes = treeStream.ToArray();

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
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(VpkSignature);
                    bw.Write(VpkVersion1);
                    bw.Write((uint)treeBytes.Length);
                    bw.Write(treeBytes);
                }

                foreach (var src in orderedSources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var input = src.OpenRead();
                    long remaining = src.Length;
                    while (remaining > 0)
                    {
                        var toRead = (int)Math.Min(copyBuf.Length, remaining);
                        var read = input.Read(copyBuf, 0, toRead);
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"流式写入 VPK 条目 {src.EntryPath} 提前结束（还缺 {remaining} 字节）。");
                        }

                        fs.Write(copyBuf, 0, read);
                        remaining -= read;
                    }
                }
            }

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

    private static uint ComputeCrc32(Stream stream)
    {
        uint crc = 0xFFFFFFFF;
        var buf = new byte[65536];
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                crc = CrcTable[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
            }
        }

        return ~crc;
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

    private static uint ComputeCrc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }
}
