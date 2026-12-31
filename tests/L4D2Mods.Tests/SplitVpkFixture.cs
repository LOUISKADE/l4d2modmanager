using ValvePak;

namespace L4D2Mods.Tests;

internal static class SplitVpkFixture
{
    // 两份正文都写入外卷，目录必须真实引用 _000 和 _001。
    internal static void Write(string indexPath)
    {
        using var package = new Package { WriteChunkSize = 256 * 1024 };
        package.SetFileName(indexPath);
        package.AddFile("first.bin", new byte[300_000], multiChunk: true);
        package.AddFile("second.bin", new byte[300_000], multiChunk: true);
        package.Write(indexPath, repack: false);
    }
}
