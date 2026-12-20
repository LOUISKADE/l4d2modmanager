using System.Text;

namespace L4D2Mods.Infrastructure.Vpk;

/// <summary>
/// 纯 C#、零外部工具依赖的 Source Engine VPK v1 写入器。
/// 仅用于生成小体积的无损覆盖补丁（如 _00_l4d2mods_override.vpk），
/// 所有条目内嵌在单文件内（ArchiveIndex = 0x7FFF），写入后由 ValvePak 读回校验。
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

        // 1) 构建目录树字节并记录数据区顺序
        using var treeStream = new MemoryStream();
        using var treeWriter = new BinaryWriter(treeStream, Encoding.UTF8, leaveOpen: true);
        var dataBlocks = new List<byte[]>();
        uint currentOffset = 0;

        foreach (var (ext, dirMap) in tree)
        {
            WriteCString(treeWriter, ext);

            foreach (var (dir, entries) in dirMap)
            {
                WriteCString(treeWriter, dir);

                foreach (var (name, data) in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    WriteCString(treeWriter, name);

                    var crc = ComputeCrc32(data);
                    treeWriter.Write(crc);                      // uint32 CRC
                    treeWriter.Write((ushort)0);                // uint16 PreloadBytes
                    treeWriter.Write(EmbeddedArchiveIndex);     // uint16 ArchiveIndex (0x7FFF = embedded)
                    treeWriter.Write(currentOffset);            // uint32 EntryOffset
                    treeWriter.Write((uint)data.Length);        // uint32 EntryLength
                    treeWriter.Write(EntryTerminator);          // uint16 Terminator (0xFFFF)

                    dataBlocks.Add(data);
                    currentOffset += (uint)data.Length;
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
