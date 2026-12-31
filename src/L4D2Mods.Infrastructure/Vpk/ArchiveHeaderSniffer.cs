using System.IO.Compression;
using System.Text;

namespace L4D2Mods.Infrastructure.Vpk;

/// <summary>非标准 VPK 文件头嗅探分类，用于区分「工坊分发的压缩/插件候选包（如 L4N）」与「损坏/空占位/网页错误页文件」。</summary>
public enum NonVpkContainerKind
{
    /// <summary>具备标准 Source VPK 魔数（0x55AA1234）或损坏归档，读取失败属于真正损坏文件。</summary>
    StandardVpkMagic = 0,

    /// <summary>0 字节或纯零占位文件（真正未下载完成或磁盘损坏）。</summary>
    EmptyOrZeroPlaceholder = 1,

    /// <summary>经中央目录结构验证可读的 ZIP 压缩包（常见于工坊分发的插件/整合包）。</summary>
    ZipArchive = 2,

    /// <summary>具备 7-Zip 魔数且满足最小头长的候选归档（仅识别文件头，未解压校验内部完整性）。</summary>
    SevenZipArchive = 3,

    /// <summary>具备 RAR 魔数且满足最小头长的候选归档（仅识别文件头，未解压校验内部完整性）。</summary>
    RarArchive = 4,

    /// <summary>具备 GZIP / XZ 魔数且满足最小封装结构的候选归档（仅识别文件头，未解压校验内部完整性）。</summary>
    GzipOrXzArchive = 5,

    /// <summary>非零、非文本、非 VPK 魔数且体积 ≥ 256 B 的未知二进制容器（如多卷分包 .002/.003 或自定义封装，需人工确认来源）。</summary>
    UnknownNonVpkBinary = 6,

    /// <summary>HTML 404 错误页、JSON 或纯文本载荷（绝非合法 VPK 或二进制分发分包）。</summary>
    TextOrHtmlErrorPayload = 7,

    /// <summary>完整解码的小型纯文本。仅表示没有可挂载资源，不推断作者意图或网络故障。</summary>
    PlainText = 8,
}

public sealed record ArchiveSniffResult
{
    public required NonVpkContainerKind Kind { get; init; }
    public required string FormatTag { get; init; }
    public required bool IsNonVpkDistributionCandidate { get; init; }
    public required string ProblemText { get; init; }
}

/// <summary>
/// 只读文件头与轻结构嗅探器：
/// L4D2 Steam 创意工坊强制后缀为 .vpk，因此部分社区插件/本地服包（如 L4N）会以 ZIP/7z/RAR 或多卷二进制改后缀上传。
/// 嗅探器将其与真正损坏、零字节占位、截断 ZIP、HTML 404/纯文本错误页精准区分，并打上结构化前缀 <c>[non-vpk:TAG]</c> 供白名单与 UI 识别。
/// </summary>
public static class ArchiveHeaderSniffer
{
    public const string NonVpkPrefix = "[non-vpk:";
    public const string PlainTextPrefix = "[text-only] ";
    internal const string LegacyTextProblem = "文件内容为网页（如 404 错误页）或纯文本，并非有效的 VPK 或二进制分包，疑似下载损坏。";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public static bool IsPlainText(string? problem) =>
        problem?.StartsWith(PlainTextPrefix, StringComparison.Ordinal) == true;

    public static ArchiveSniffResult Sniff(string filePath, string? rawVpkError = null)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0)
            {
                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.EmptyOrZeroPlaceholder,
                    FormatTag = "EMPTY",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = string.IsNullOrWhiteSpace(rawVpkError)
                        ? "VPK 文件为空（0 字节），可能是工坊尚未下载完成或文件已损坏。"
                        : $"VPK 文件为空或损坏：{rawVpkError}",
                };
            }

            Span<byte> buf = stackalloc byte[4096];
            int read;
            bool complete;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var requested = fs.Length <= buf.Length ? buf.Length : 512;
                read = fs.ReadAtLeast(buf[..requested], requested, throwOnEndOfStream: false);
                complete = read == info.Length && read == fs.Length;
            }

            if (read >= 4 && buf[0] == 0x34 && buf[1] == 0x12 && buf[2] == 0xAA && buf[3] == 0x55)
            {
                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.StandardVpkMagic,
                    FormatTag = "VPK",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = string.IsNullOrWhiteSpace(rawVpkError)
                        ? "VPK 结构损坏，无法解析目录。"
                        : $"VPK 读取失败: {rawVpkError}",
                };
            }

            var allZero = true;
            for (var i = 0; i < read; i++)
            {
                if (buf[i] != 0)
                {
                    allZero = false;
                    break;
                }
            }

            if (allZero)
            {
                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.EmptyOrZeroPlaceholder,
                    FormatTag = "ZERO",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = "文件内容全为零字节（占位未下载完成或磁盘损坏）。",
                };
            }

            // ZIP: 50 4B 03 04 / 50 4B 05 06 / 50 4B 07 08 -> 必须经只读 ZipArchive 校验中央目录结构，拦截仅含魔数的截断坏包
            if (read >= 4 && buf[0] == 0x50 && buf[1] == 0x4B
                && ((buf[2] == 0x03 && buf[3] == 0x04)
                    || (buf[2] == 0x05 && buf[3] == 0x06)
                    || (buf[2] == 0x07 && buf[3] == 0x08)))
            {
                if (IsReadableZipArchive(filePath, info.Length))
                {
                    return BuildNonVpk("ZIP", NonVpkContainerKind.ZipArchive,
                        "候选非标准 VPK 容器（已验证 ZIP 中央目录可读，常见于工坊分发的插件/资源包如 L4N；确认来源可信后可加入白名单）。");
                }

                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.StandardVpkMagic,
                    FormatTag = "CORRUPT-ZIP",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = "文件虽以 ZIP 魔数开头但中央目录损坏或已截断，疑似下载不完整，请勿加入白名单。",
                };
            }

            // 7-Zip: 37 7A BC AF 27 1C，规范签名头固定 32 字节且主版本为 0x00
            if (read >= 8 && info.Length >= 32
                && buf[0] == 0x37 && buf[1] == 0x7A && buf[2] == 0xBC && buf[3] == 0xAF && buf[4] == 0x27 && buf[5] == 0x1C
                && buf[6] == 0x00)
            {
                return BuildNonVpk("7Z", NonVpkContainerKind.SevenZipArchive,
                    "候选非标准 VPK 容器（仅识别 7-Zip 文件头，未解压校验内部完整性；确认来源可信后可加入白名单）。");
            }

            // RAR4 / RAR5: 52 61 72 21 1A 07 + 最小头长 20 字节
            if (read >= 7 && info.Length >= 20
                && buf[0] == 0x52 && buf[1] == 0x61 && buf[2] == 0x72 && buf[3] == 0x21 && buf[4] == 0x1A && buf[5] == 0x07
                && (buf[6] == 0x00 || buf[6] == 0x01))
            {
                return BuildNonVpk("RAR", NonVpkContainerKind.RarArchive,
                    "候选非标准 VPK 容器（仅识别 RAR 文件头，未解压校验内部完整性；确认来源可信后可加入白名单）。");
            }

            // GZIP (1F 8B 08, 最小 18B) 或 XZ (FD 37 7A 58 5A 00, 最小 32B 且尾魔数 59 5A)
            var isGzip = read >= 3 && info.Length >= 18 && buf[0] == 0x1F && buf[1] == 0x8B && buf[2] == 0x08;
            var isXz = read >= 6 && info.Length >= 32
                       && buf[0] == 0xFD && buf[1] == 0x37 && buf[2] == 0x7A && buf[3] == 0x58 && buf[4] == 0x5A && buf[5] == 0x00
                       && HasXzFooterMagic(filePath, info.Length);
            if (isGzip || isXz)
            {
                return BuildNonVpk("ARCHIVE", NonVpkContainerKind.GzipOrXzArchive,
                    "候选非标准 VPK 容器（仅识别压缩归档头，未解压校验内部完整性；确认来源可信后可加入白名单）。");
            }

            // Workshop can deliver a complete text notice under a .vpk name. Do not
            // infer a failed download from its size, or propagate untrusted text into UI/logs.
            if (complete && IsPlainDocument(buf[..read]))
                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.PlainText,
                    FormatTag = "TEXT-ONLY",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = PlainTextPrefix + "文件内容为纯文本，游戏无法将其作为 VPK 挂载。请核对来源说明。",
                };

            // Page/error responses and ambiguous text never qualify for the archive whitelist.
            if (LooksLikeTextOrHtmlPayload(buf[..read]))
            {
                return new ArchiveSniffResult
                {
                    Kind = NonVpkContainerKind.TextOrHtmlErrorPayload,
                    FormatTag = "TEXT",
                    IsNonVpkDistributionCandidate = false,
                    ProblemText = "内容为网页、错误响应或可读片段，无法作为 VPK 挂载。请核对文件来源和下载状态。",
                };
            }

            // 非零、非文本、非 VPK 魔数且体积 >= 256 字节（如多卷分包 .002/.003 或自定义插件封装，需用户自行确认）
            if (info.Length >= 256)
            {
                return BuildNonVpk("NON-VPK", NonVpkContainerKind.UnknownNonVpkBinary,
                    "未识别文件头（仅检测到非文本二进制数据，未校验完整性；若确认是工坊多卷分包或 L4N 等插件包可手动加入白名单）。");
            }

            return new ArchiveSniffResult
            {
                Kind = NonVpkContainerKind.StandardVpkMagic,
                FormatTag = "CORRUPT",
                IsNonVpkDistributionCandidate = false,
                ProblemText = string.IsNullOrWhiteSpace(rawVpkError)
                    ? "文件过小且不含有效 VPK 头，疑似损坏。"
                    : $"VPK 读取失败: {rawVpkError}",
            };
        }
        catch (Exception ex)
        {
            return new ArchiveSniffResult
            {
                Kind = NonVpkContainerKind.StandardVpkMagic,
                FormatTag = "IOERR",
                IsNonVpkDistributionCandidate = false,
                ProblemText = string.IsNullOrWhiteSpace(rawVpkError)
                    ? $"VPK 读取异常: {ex.Message}"
                    : $"VPK 读取失败: {rawVpkError}",
            };
        }

        static ArchiveSniffResult BuildNonVpk(string tag, NonVpkContainerKind kind, string detail) => new()
        {
            Kind = kind,
            FormatTag = tag,
            IsNonVpkDistributionCandidate = true,
            ProblemText = $"{NonVpkPrefix}{tag}] {detail}",
        };
    }

    private static bool IsReadableZipArchive(string filePath, long fileLength)
    {
        if (fileLength < 22)
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            _ = zip.Entries.Count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasXzFooterMagic(string filePath, long fileLength)
    {
        if (fileLength < 32)
        {
            return false;
        }

        try
        {
            Span<byte> tail = stackalloc byte[2];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(-2, SeekOrigin.End);
            return fs.Read(tail) == 2 && tail[0] == 0x59 && tail[1] == 0x5A;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPlainDocument(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return false; }
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'))) return false;
        var clean = text.Trim();
        if (clean.Length == 0 || clean[0] is '<' or '{' or '[' ||
            clean.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("Error ", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("Access Denied", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("Not Found", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("403", StringComparison.Ordinal) || clean.StartsWith("404", StringComparison.Ordinal))
            return false;
        return clean.Any(char.IsLetter);
    }

    private static bool LooksLikeTextOrHtmlPayload(ReadOnlySpan<byte> sample)
    {
        if (sample.IsEmpty)
        {
            return false;
        }

        // 跳过 UTF-8 BOM
        var slice = sample;
        if (slice.Length >= 3 && slice[0] == 0xEF && slice[1] == 0xBB && slice[2] == 0xBF)
        {
            slice = slice[3..];
        }

        // 检查明显 HTML / XML / JSON / 纯文本开头
        var textPrefix = Encoding.UTF8.GetString(slice[..Math.Min(slice.Length, 128)]).TrimStart();
        if (textPrefix.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || textPrefix.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || textPrefix.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
            || textPrefix.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
            || textPrefix.StartsWith("<body", StringComparison.OrdinalIgnoreCase)
            || textPrefix.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 统计是否几乎全部为可打印 ASCII / 空白字符且无 NUL/二进制控制字节
        var printableOrUtf8 = 0;
        for (var i = 0; i < slice.Length; i++)
        {
            var b = slice[i];
            if (b == 0x00)
            {
                return false;
            }

            if (b is 0x09 or 0x0A or 0x0D || (b >= 0x20 && b <= 0x7E) || b >= 0x80)
            {
                printableOrUtf8++;
            }
        }

        return printableOrUtf8 * 100 >= slice.Length * 92;
    }

    /// <summary>解析缓存于 <c>CachedMod.Problem</c> 中的非标准 VPK 标签（无需迁移 SQLite Schema）。</summary>
    public static bool TryParseNonVpkProblem(string? problem, out string formatTag, out string cleanDetail)
    {
        formatTag = string.Empty;
        cleanDetail = problem ?? string.Empty;
        if (string.IsNullOrWhiteSpace(problem) || !problem.StartsWith(NonVpkPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var endIdx = problem.IndexOf(']', NonVpkPrefix.Length);
        if (endIdx <= NonVpkPrefix.Length)
        {
            return false;
        }

        formatTag = problem[NonVpkPrefix.Length..endIdx].Trim();
        cleanDetail = problem[(endIdx + 1)..].Trim();
        return !string.IsNullOrEmpty(formatTag);
    }

    internal static bool HasValidVpkMagic(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        return stream.ReadAtLeast(header, 4, throwOnEndOfStream: false) == 4
               && header[0] == 0x34 && header[1] == 0x12 && header[2] == 0xAA && header[3] == 0x55;
    }

    /// <summary>判断某文件是否为标准 Source VPK 魔数（用于硬链接/合包前快速防呆）。</summary>
    public static bool HasValidVpkMagic(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return HasValidVpkMagic(fs);
        }
        catch
        {
            return false;
        }
    }
}
