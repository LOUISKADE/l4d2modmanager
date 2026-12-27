using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace L4D2Mods.Desktop.Services;

/// <summary>
/// 免费开源署名与防篡改自检守卫：
/// - 将作者署名、免费防倒卖提示与篡改告警以分片掩码字节保存，运行时动态还原并校验 SHA-256 摘要，避免被直接十六进制/资源替换抹去；
/// - 联动校验程序集版权元数据与主窗口可视化水印节点的存在性、可见性与文本一致性；
/// - 对正常免费使用的玩家零打扰、零联网、零第三方加壳（绝不触发杀软误报）；若检测到二进制篡改或隐藏水印，自动弹出不可关闭的防倒卖警示横幅。
/// </summary>
public static class AppAttributionGuard
{
    private static readonly byte[] BrandShortMasked =
    {
        0x2F, 0x75, 0x1C, 0x45, 0xEE, 0x9A, 0xD1, 0x3C, 0xFA, 0xCF, 0xB6, 0x7E, 0x5A,
    };

    private static readonly byte[] WatermarkStampMasked =
    {
        0x50, 0x6B, 0xB8, 0xC1, 0xF3, 0xEA, 0x71, 0x3C, 0x53, 0xEB, 0x9C, 0xF4, 0x97, 0x2B, 0x3C, 0x07,
        0xBC, 0xBB, 0x70, 0xB7, 0x2D, 0x9F, 0xA6, 0xEE, 0x85, 0xCA, 0x97, 0x21, 0x58, 0xAB, 0x63, 0x44,
        0x3F, 0x01, 0xD3,
    };

    private static readonly byte[] AntiResaleNoticeMasked =
    {
        0xB6, 0xE9, 0x36, 0x57, 0x59, 0xA6, 0xCA, 0xE8, 0xCE, 0x7A, 0x56, 0x56, 0x2C, 0x73, 0xB1, 0xD0,
        0x39, 0x2A, 0x56, 0x95, 0x78, 0x36, 0x0B, 0xCA, 0xB2, 0x9E, 0x32, 0xD1, 0xEC, 0x39, 0x42, 0x72,
        0x75, 0xF0, 0xBF, 0xD2, 0x6C, 0x1D, 0x77, 0x16, 0xA4, 0xBD, 0x84, 0x3D, 0x3C, 0x34, 0x79, 0x8A,
        0xA5, 0xDD, 0x09, 0x40, 0x68, 0x75, 0xF9, 0xF8, 0xF5, 0x6B, 0x25, 0x77, 0x18, 0x9A, 0xDE, 0x83,
        0x24, 0x0C, 0x3D, 0x76, 0xAC, 0xAF, 0xE6, 0x05, 0x5D, 0x50, 0xA3, 0xC2, 0xE3, 0xF7, 0x75, 0x3B,
        0x62, 0xE0, 0x8C, 0xCD, 0x93, 0x2A, 0x05, 0x07, 0xB3, 0xB5, 0xBA, 0xC3, 0x25, 0x29, 0x52, 0xA6,
        0xD4, 0xEC, 0xCA, 0x70, 0x78, 0x65, 0xE6, 0x9C, 0xEF, 0x9A, 0x09, 0x4C, 0x09, 0x9C, 0x85, 0xB2,
        0x00, 0x25, 0x2C, 0x43, 0xAA, 0xDC, 0xE7, 0x35, 0x4C, 0x75, 0x4C, 0xF1, 0xB6, 0xC4, 0x63, 0x2B,
        0x42, 0x10, 0x97, 0xA9, 0x8B, 0x35, 0x2F,
    };

    private static readonly byte[] TamperAlertTextMasked =
    {
        0x3C, 0x5C, 0xA4, 0xAF, 0xDB, 0x18, 0x5D, 0x55, 0xB2, 0xC0, 0xE4, 0xFA, 0x73, 0x01, 0x6F, 0xE2,
        0x97, 0xFD, 0x91, 0x09, 0x33, 0x05, 0x80, 0xBB, 0xB4, 0xC7, 0x28, 0x24, 0x6B, 0xBB, 0xD9, 0xD4,
        0xD7, 0x78, 0x6B, 0x48, 0xE8, 0xA7, 0xE1, 0x92, 0x1E, 0x4B, 0x0B, 0x87, 0xA7, 0xBF, 0x3C, 0x19,
        0x2D, 0x74, 0x83, 0xDE, 0xD7, 0x0B, 0x4D, 0x4D, 0x60, 0xF2, 0xB1, 0xF7, 0x62, 0x14, 0x7E, 0x13,
        0x8E, 0x86, 0x83, 0x00, 0x26, 0x3C, 0x44, 0x9C, 0xA4, 0xCA, 0x2F, 0x56, 0x5F, 0x73, 0xC6, 0xF5,
        0xD2, 0x6B, 0x0D, 0x5C, 0x1B, 0xA6, 0xC5, 0x85, 0x26, 0x0E, 0x39, 0xBD, 0xA6, 0xAD, 0xCA, 0x05,
        0x55, 0x63, 0x88, 0xC1, 0xE1, 0xC4, 0x70, 0x13, 0x46, 0xE2, 0xAB, 0xD7, 0x56, 0xD9, 0x27, 0x4E,
        0x93, 0xC0, 0xE8, 0xE3, 0xD2, 0xAC, 0x9D, 0x64, 0x48, 0x24, 0x5C, 0x45, 0x7E, 0x65, 0xF5, 0x9B,
        0xC2, 0x99, 0x32, 0x70, 0xCE, 0x54, 0x51, 0x29, 0xCA, 0xD2, 0xAE, 0x12, 0x96, 0xB9,
    };

    private static readonly byte[] ExpectedDigestMasked =
    {
        0xEF, 0xF4, 0x10, 0x18, 0x46, 0x89, 0x73, 0x27, 0x11, 0x49, 0x55, 0xC7, 0x58, 0x60, 0x98, 0xD3,
        0x6A, 0x88, 0x20, 0x84, 0xE1, 0x5D, 0x47, 0xDE, 0xB8, 0xCF, 0x18, 0x2F, 0x74, 0xA3, 0x7E, 0xC0,
    };

    private static string Decode(byte[] masked, byte seed, int stride = 37, int bias = 19)
    {
        var raw = new byte[masked.Length];
        for (var i = 0; i < masked.Length; i++)
        {
            var mask = (byte)((seed + (i * stride) + bias) & 0xFF);
            raw[i] = (byte)(masked[i] ^ mask);
        }

        return Encoding.UTF8.GetString(raw);
    }

    private static byte[] DecodeBytes(byte[] masked, byte seed, int stride, int bias)
    {
        var raw = new byte[masked.Length];
        for (var i = 0; i < masked.Length; i++)
        {
            var mask = (byte)((seed + (i * stride) + bias) & 0xFF);
            raw[i] = (byte)(masked[i] ^ mask);
        }

        return raw;
    }

    public static string BrandShort { get; } = Decode(BrandShortMasked, 0x5A);
    public static string WatermarkStamp { get; } = Decode(WatermarkStampMasked, 0xA3);
    public static string AntiResaleNotice { get; } = Decode(AntiResaleNoticeMasked, 0x3D);
    public static string TamperAlertText { get; } = Decode(TamperAlertTextMasked, 0xC7);

    // 英文态同步派生自已校验的核心品牌标识（不弱化主 SHA-256 自检；紧凑排版避免 212px 侧栏截断）
    public static string WatermarkStampEn => $"Free & Open · Bilibili: {ExtractCreatorHandle()}";
    public static string AntiResaleNoticeEn =>
        $"Published free & open source by Bilibili: {ExtractCreatorHandle()}. There is NO paid version or license key. If you paid for this app, request a refund and report the reseller!";
    public static string TamperAlertTextEn =>
        $"Attribution or watermark tampering detected! Official releases are 100% free & open source from Bilibili: {ExtractCreatorHandle()} and GitHub.";

    public static string CurrentWatermarkStamp => Loc.IsEnglish ? WatermarkStampEn : WatermarkStamp;
    public static string CurrentAntiResaleNotice => Loc.IsEnglish ? AntiResaleNoticeEn : AntiResaleNotice;
    public static string CurrentTamperAlertText => Loc.IsEnglish ? TamperAlertTextEn : TamperAlertText;

    private static string ExtractCreatorHandle()
    {
        var idx = BrandShort.IndexOf('：', StringComparison.Ordinal);
        return idx >= 0 && idx + 1 < BrandShort.Length ? BrandShort[(idx + 1)..] : BrandShort;
    }

    /// <summary>校验分片署名荷载的 SHA-256 完整性以及当前程序集版权元数据是否保持一致。</summary>
    public static bool VerifyRuntimeIntegrity(Assembly? targetAssembly = null)
    {
        try
        {
            var combined = $"{BrandShort}|{WatermarkStamp}|{AntiResaleNotice}|{TamperAlertText}";
            var actualDigest = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
            var expectedDigest = DecodeBytes(ExpectedDigestMasked, 0x6E, stride: 29, bias: 11);
            if (!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest))
            {
                return false;
            }

            var asm = targetAssembly ?? typeof(AppAttributionGuard).Assembly;
            var copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
            if (string.IsNullOrWhiteSpace(copyright)
                || !copyright.Contains(BrandShort, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>校验可视化水印元素是否被篡改、隐藏或拉低透明度（同时支持中/英双语正版水印）。</summary>
    public static bool VerifyVisualWatermarks(params TextBlock?[] watermarkElements)
    {
        if (watermarkElements is null || watermarkElements.Length == 0)
        {
            return false;
        }

        foreach (var tb in watermarkElements)
        {
            if (tb is null)
            {
                return false;
            }

            if (tb.Visibility != Visibility.Visible || tb.Opacity < 0.25)
            {
                return false;
            }

            var matchesZh = string.Equals(tb.Text, WatermarkStamp, StringComparison.Ordinal);
            var matchesEn = string.Equals(tb.Text, WatermarkStampEn, StringComparison.Ordinal);
            if (!matchesZh && !matchesEn)
            {
                return false;
            }
        }

        return true;
    }
}
