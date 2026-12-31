using System.Globalization;
using System.Runtime.InteropServices;

namespace L4D2Mods.Infrastructure.Configuration;

/// <summary>
/// Lossless Windows ANSI (CP_ACP / GBK CP936) codec backed by kernel32 P/Invoke.
/// Requires strict invalid-char rejection AND exact byte-for-byte round-trip before accepting a decoding.
/// </summary>
internal static class NativeAnsiCodec
{
    private const uint MbErrInvalidChars = 0x00000008;
    private const uint WcNoBestFitChars = 0x00000400;
    private const uint WcErrInvalidChars = 0x00000080;
    private const uint Gb18030CodePage = 54936;
    private const uint Utf8CodePage = 65001;
    private const uint GbkCodePage = 936;
    private const string Prefix = "ansi-";

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        byte[] lpMultiByteStr,
        int cbMultiByte,
        [Out] char[]? lpWideCharStr,
        int cchWideChar);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WideCharToMultiByte(
        uint codePage,
        uint dwFlags,
        char[] lpWideCharStr,
        int cchWideChar,
        [Out] byte[]? lpMultiByteStr,
        int cbMultiByte,
        IntPtr lpDefaultChar,
        out int lpUsedDefaultChar);

    // GB18030 requires both default-character pointers to be null.
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WideCharToMultiByte(
        uint codePage, uint dwFlags, char[] lpWideCharStr, int cchWideChar,
        [Out] byte[]? lpMultiByteStr, int cbMultiByte, IntPtr lpDefaultChar, IntPtr lpUsedDefaultChar);

    internal static bool TryParseAnsiCodePage(string? encodingName, out uint codePage)
    {
        codePage = 0;
        if (string.IsNullOrEmpty(encodingName) || !encodingName.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        if (!uint.TryParse(encodingName.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var cp))
            return false;
        if (cp == 0 || cp == Utf8CodePage)
            return false;
        codePage = cp;
        return true;
    }

    internal static uint ActiveCodePage { get; } = OperatingSystem.IsWindows() ? GetACP() : 0;

    // Let the reader compare every reversible interpretation before trusting a filename.
    internal static IEnumerable<(string Text, string Name)> DecodeCandidates(byte[] raw, uint acp)
    {
        if (!OperatingSystem.IsWindows() || raw.Length == 0) yield break;
        foreach (var cp in acp is 0 or Utf8CodePage or GbkCodePage ? new[] { GbkCodePage } : new[] { acp, GbkCodePage })
        {
            if (!TryDecodeStrict(raw, cp, out var text) || text.Any(c => c is >= '\u0080' and <= '\u009f'))
                continue;
            if (TryEncode(text, cp, out var encoded) && encoded.AsSpan().SequenceEqual(raw))
                yield return (text, Prefix + cp.ToString(CultureInfo.InvariantCulture));
        }
    }

    internal static bool TryDecodeStrict(byte[] raw, uint codePage, out string text)
    {
        text = string.Empty;
        if (raw.Length == 0)
            return true;

        try
        {
            var charCount = MultiByteToWideChar(codePage, MbErrInvalidChars, raw, raw.Length, null, 0);
            if (charCount <= 0) return false;
            var chars = new char[charCount];
            var written = MultiByteToWideChar(codePage, MbErrInvalidChars, raw, raw.Length, chars, chars.Length);
            if (written != charCount) return false;
            text = new string(chars, 0, written);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    internal static bool TryEncodeStrict(string text, uint codePage, out byte[] bytes)
    {
        // usedDefault alone misses best-fit mappings. New text must survive in both directions.
        if (TryEncode(text, codePage, out bytes) && TryDecodeStrict(bytes, codePage, out var check) &&
            string.Equals(text, check, StringComparison.Ordinal)) return true;
        bytes = Array.Empty<byte>();
        return false;
    }

    private static bool TryEncode(string text, uint codePage, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (text.Length == 0)
            return true;

        try
        {
            var chars = text.ToCharArray();
            int Encode(byte[]? output)
            {
                var length = output?.Length ?? 0;
                if (codePage == Gb18030CodePage)
                    return WideCharToMultiByte(codePage, WcErrInvalidChars, chars, chars.Length, output, length, IntPtr.Zero, IntPtr.Zero);
                var count = WideCharToMultiByte(codePage, WcNoBestFitChars, chars, chars.Length,
                    output, length, IntPtr.Zero, out var usedDefault);
                return usedDefault == 0 ? count : 0;
            }

            var byteCount = Encode(null);
            if (byteCount <= 0) return false;
            var buffer = new byte[byteCount];
            if (Encode(buffer) != byteCount) return false;
            bytes = buffer;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
}
