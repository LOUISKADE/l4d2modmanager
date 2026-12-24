using System.Windows.Media;

namespace L4D2Mods.Desktop.Services;

/// <summary>单个预设主题的元数据与缩略色卡（纯内存冻结画刷，零硬编码字符串）。</summary>
public sealed record ThemePresetInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string EnglishTag { get; init; }
    public required bool IsDark { get; init; }
    public required string Description { get; init; }
    public required SolidColorBrush SwatchBase { get; init; }
    public required SolidColorBrush SwatchSurface { get; init; }
    public required SolidColorBrush SwatchBrand { get; init; }
    public required SolidColorBrush SwatchAccent { get; init; }
    public required SolidColorBrush SwatchText { get; init; }

    public string PolarityLabel => IsDark ? "深色" : "浅色";
}

/// <summary>
/// 全部 16 套同构主题预设目录（原有 Safehouse / CEDA + 14 套取自 VibeHub 设计风格图鉴）。
/// </summary>
public static class ThemeCatalog
{
    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static IReadOnlyList<ThemePresetInfo> All { get; } = new[]
    {
        new ThemePresetInfo
        {
            Id = ThemeService.SafehouseTheme,
            DisplayName = "Safehouse 暖炭",
            EnglishTag = "Default Dark",
            IsDark = true,
            Description = "默认暖炭暗底配安全屋绯红标与羊皮纸白字",
            SwatchBase = Frozen(0x0F, 0x0F, 0x11),
            SwatchSurface = Frozen(0x17, 0x17, 0x1A),
            SwatchBrand = Frozen(0xC8, 0x37, 0x2D),
            SwatchAccent = Frozen(0xEC, 0xE9, 0xE3),
            SwatchText = Frozen(0xEC, 0xE9, 0xE3),
        },
        new ThemePresetInfo
        {
            Id = ThemeService.CedaTheme,
            DisplayName = "CEDA 冷石板",
            EnglishTag = "High-Contrast Dark",
            IsDark = true,
            Description = "高对比冷石板暗底、警示琥珀与青色补丁信号",
            SwatchBase = Frozen(0x0D, 0x10, 0x14),
            SwatchSurface = Frozen(0x14, 0x19, 0x20),
            SwatchBrand = Frozen(0xD9, 0xA2, 0x1B),
            SwatchAccent = Frozen(0x3F, 0xB6, 0xC9),
            SwatchText = Frozen(0xE4, 0xEA, 0xF0),
        },
        new ThemePresetInfo
        {
            Id = "Minimal",
            DisplayName = "现代简约",
            EnglishTag = "Minimalism",
            IsDark = false,
            Description = "干净浅灰白画布、极细分割线与近黑高对比正文",
            SwatchBase = Frozen(0xF8, 0xF8, 0xFA),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0x18, 0x18, 0x1B),
            SwatchAccent = Frozen(0x0A, 0x0A, 0x0C),
            SwatchText = Frozen(0x0A, 0x0A, 0x0C),
        },
        new ThemePresetInfo
        {
            Id = "Notion",
            DisplayName = "Notion 暖纸",
            EnglishTag = "Notion Style",
            IsDark = false,
            Description = "暖灰稿纸底、纯白文档卡片、墨棕字与协作蓝",
            SwatchBase = Frozen(0xF7, 0xF7, 0xF5),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0x23, 0x83, 0xE2),
            SwatchAccent = Frozen(0x37, 0x35, 0x2F),
            SwatchText = Frozen(0x37, 0x35, 0x2F),
        },
        new ThemePresetInfo
        {
            Id = "Glass",
            DisplayName = "玻璃拟态",
            EnglishTag = "Glassmorphism",
            IsDark = true,
            Description = "深海极光底与半透明冰蓝磨砂卡，配背景图尤佳",
            SwatchBase = Frozen(0x0A, 0x11, 0x20),
            SwatchSurface = Frozen(0x16, 0x25, 0x42),
            SwatchBrand = Frozen(0x38, 0xBD, 0xF8),
            SwatchAccent = Frozen(0x7D, 0xD3, 0xFC),
            SwatchText = Frozen(0xF0, 0xF6, 0xFF),
        },
        new ThemePresetInfo
        {
            Id = "Brutalism",
            DisplayName = "新粗野",
            EnglishTag = "Neo-Brutalism",
            IsDark = false,
            Description = "奶油白底、高对比黑描边硬影与明黄荧光粉撞色",
            SwatchBase = Frozen(0xFF, 0xFD, 0xF5),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0xFF, 0x3B, 0x9A),
            SwatchAccent = Frozen(0xFF, 0xDE, 0x03),
            SwatchText = Frozen(0x11, 0x11, 0x11),
        },
        new ThemePresetInfo
        {
            Id = "Swiss",
            DisplayName = "瑞士排版",
            EnglishTag = "Swiss Style",
            IsDark = false,
            Description = "展览纸白底、严整网格黑字与经典瑞士红单点强调",
            SwatchBase = Frozen(0xF4, 0xF3, 0xEF),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0xE1, 0x25, 0x1B),
            SwatchAccent = Frozen(0xE1, 0x25, 0x1B),
            SwatchText = Frozen(0x11, 0x11, 0x11),
        },
        new ThemePresetInfo
        {
            Id = "Editorial",
            DisplayName = "杂志编辑",
            EnglishTag = "Editorial",
            IsDark = false,
            Description = "画册暖白纸面、深褐正文与复古勃艮第酒红点缀",
            SwatchBase = Frozen(0xFA, 0xF7, 0xF2),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0x8C, 0x2F, 0x39),
            SwatchAccent = Frozen(0x2B, 0x24, 0x1E),
            SwatchText = Frozen(0x1E, 0x1B, 0x18),
        },
        new ThemePresetInfo
        {
            Id = "Terminal",
            DisplayName = "终端极客",
            EnglishTag = "Terminal",
            IsDark = true,
            Description = "经典 CRT 墨黑底与磷光荧光绿命令行视觉",
            SwatchBase = Frozen(0x06, 0x0A, 0x07),
            SwatchSurface = Frozen(0x0B, 0x14, 0x0E),
            SwatchBrand = Frozen(0x22, 0xC5, 0x5E),
            SwatchAccent = Frozen(0x4A, 0xDE, 0x80),
            SwatchText = Frozen(0x86, 0xEF, 0xAC),
        },
        new ThemePresetInfo
        {
            Id = "Wabisabi",
            DisplayName = "日式侘寂",
            EnglishTag = "Wabi-sabi",
            IsDark = false,
            Description = "和纸米白底、低刺激大地枯墨与朱红印章点缀",
            SwatchBase = Frozen(0xF3, 0xEF, 0xE6),
            SwatchSurface = Frozen(0xFA, 0xF7, 0xF0),
            SwatchBrand = Frozen(0xB8, 0x43, 0x2E),
            SwatchAccent = Frozen(0x4A, 0x42, 0x38),
            SwatchText = Frozen(0x2F, 0x2A, 0x24),
        },
        new ThemePresetInfo
        {
            Id = "ArtDeco",
            DisplayName = "装饰艺术",
            EnglishTag = "Art Deco",
            IsDark = true,
            Description = "午夜墨玉深底、香槟象牙字与复古鎏金几何边框",
            SwatchBase = Frozen(0x0C, 0x10, 0x17),
            SwatchSurface = Frozen(0x13, 0x19, 0x24),
            SwatchBrand = Frozen(0xD4, 0xAF, 0x37),
            SwatchAccent = Frozen(0xD4, 0xAF, 0x37),
            SwatchText = Frozen(0xF5, 0xEB, 0xD6),
        },
        new ThemePresetInfo
        {
            Id = "Cyberpunk",
            DisplayName = "赛博朋克",
            EnglishTag = "Cyberpunk",
            IsDark = true,
            Description = "深渊夜城暗底、电光青主行动与品红霓虹警示",
            SwatchBase = Frozen(0x07, 0x08, 0x12),
            SwatchSurface = Frozen(0x10, 0x13, 0x25),
            SwatchBrand = Frozen(0xFF, 0x2A, 0x85),
            SwatchAccent = Frozen(0x00, 0xF0, 0xFF),
            SwatchText = Frozen(0xED, 0xF2, 0xF7),
        },
        new ThemePresetInfo
        {
            Id = "RetroOs",
            DisplayName = "复古桌面",
            EnglishTag = "Retro OS",
            IsDark = false,
            Description = "经典 Win95 系统灰窗体、青绿桌底与深蓝标题栏",
            SwatchBase = Frozen(0xC9, 0xD6, 0xD6),
            SwatchSurface = Frozen(0xE6, 0xE4, 0xDF),
            SwatchBrand = Frozen(0x00, 0x80, 0x80),
            SwatchAccent = Frozen(0x00, 0x00, 0x80),
            SwatchText = Frozen(0x11, 0x11, 0x11),
        },
        new ThemePresetInfo
        {
            Id = "Braun",
            DisplayName = "博朗功能",
            EnglishTag = "Braun",
            IsDark = false,
            Description = "德国老收音机暖灰哑光底与迪特·拉姆斯单点亮橙",
            SwatchBase = Frozen(0xEA, 0xE7, 0xE1),
            SwatchSurface = Frozen(0xF5, 0xF3, 0xEE),
            SwatchBrand = Frozen(0xE8, 0x5D, 0x04),
            SwatchAccent = Frozen(0x1E, 0x1D, 0x1B),
            SwatchText = Frozen(0x1E, 0x1D, 0x1B),
        },
        new ThemePresetInfo
        {
            Id = "Risograph",
            DisplayName = "孔版印刷",
            EnglishTag = "Risograph",
            IsDark = false,
            Description = "暖棉纸底、钴蓝专色油墨正文与荧光珊瑚粉叠印",
            SwatchBase = Frozen(0xFA, 0xF4, 0xE8),
            SwatchSurface = Frozen(0xFF, 0xFD, 0xF8),
            SwatchBrand = Frozen(0xFF, 0x4D, 0x6D),
            SwatchAccent = Frozen(0xFF, 0x4D, 0x6D),
            SwatchText = Frozen(0x1C, 0x2E, 0x6E),
        },
        new ThemePresetInfo
        {
            Id = "Clay",
            DisplayName = "黏土拟态",
            EnglishTag = "Claymorphism",
            IsDark = false,
            Description = "薰衣草柔粉彩底、膨润奶油白卡与明快柔紫点缀",
            SwatchBase = Frozen(0xF3, 0xEF, 0xFA),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchBrand = Frozen(0xEC, 0x48, 0x99),
            SwatchAccent = Frozen(0x6D, 0x4A, 0xFF),
            SwatchText = Frozen(0x2A, 0x21, 0x40),
        },
    };

    private static readonly Dictionary<string, ThemePresetInfo> ById =
        All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    public static string Normalize(string? name)
    {
        var key = name?.Trim();
        if (!string.IsNullOrEmpty(key) && ById.TryGetValue(key, out var preset))
        {
            return preset.Id;
        }

        return ThemeService.SafehouseTheme;
    }

    public static ThemePresetInfo GetOrDefault(string? name) =>
        ById.TryGetValue(Normalize(name), out var preset) ? preset : All[0];
}
