using System.Windows;
using System.Windows.Media;

namespace L4D2Mods.Desktop.Services;

/// <summary>单个预设主题的元数据与结构级缩略预览卡片令牌（纯内存冻结画刷，零硬编码字符串）。</summary>
public sealed record ThemePresetInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string EnglishTitle { get; init; } = string.Empty;
    public required string EnglishTag { get; init; }
    public required string StyleCue { get; init; }
    public string StyleCueEn { get; init; } = string.Empty;
    public required bool IsDark { get; init; }
    public required string Description { get; init; }
    public required SolidColorBrush SwatchBase { get; init; }
    public required SolidColorBrush SwatchSurface { get; init; }
    public required SolidColorBrush SwatchTitleBar { get; init; }
    public required SolidColorBrush SwatchStroke { get; init; }
    public required SolidColorBrush SwatchBrand { get; init; }
    public required SolidColorBrush SwatchAccent { get; init; }
    public required SolidColorBrush SwatchText { get; init; }
    public required SolidColorBrush SwatchShadow { get; init; }
    public required CornerRadius SwatchRadius { get; init; }
    public required Thickness SwatchBorderThickness { get; init; }
    public required Thickness SwatchShadowOffset { get; init; }

    public string PolarityLabel => IsDark ? "深色" : "浅色";
}

/// <summary>
/// 全部 16 套结构级同构主题预设目录（原有 Safehouse / CEDA + 14 套取自 VibeHub 设计风格图鉴，
/// 每套独立定义几何圆角、边框/斜面/硬投影/双框骨架、字体排印与画布矢量微纹理）。
/// </summary>
public static class ThemeCatalog
{
    private static SolidColorBrush Frozen(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public static IReadOnlyList<ThemePresetInfo> All { get; } = new[]
    {
        new ThemePresetInfo
        {
            Id = ThemeService.SafehouseTheme,
            DisplayName = "Safehouse 暖炭",
            EnglishTitle = "Safehouse Charcoal",
            EnglishTag = "Tactical Dark",
            StyleCue = "暖炭战术 · 绯红圆角",
            StyleCueEn = "Warm Charcoal · Crimson",
            IsDark = true,
            Description = "默认暖炭暗底配安全屋绯红标与羊皮纸白字",
            SwatchBase = Frozen(0x0F, 0x0F, 0x11),
            SwatchSurface = Frozen(0x17, 0x17, 0x1A),
            SwatchTitleBar = Frozen(0x0A, 0x0A, 0x0B),
            SwatchStroke = Frozen(0x38, 0x38, 0x3F),
            SwatchBrand = Frozen(0xC8, 0x37, 0x2D),
            SwatchAccent = Frozen(0xEC, 0xE9, 0xE3),
            SwatchText = Frozen(0xEC, 0xE9, 0xE3),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x45),
            SwatchRadius = new CornerRadius(5),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0, 1, 0, -1),
        },
        new ThemePresetInfo
        {
            Id = ThemeService.CedaTheme,
            DisplayName = "CEDA 冷石板",
            EnglishTitle = "CEDA Slate",
            EnglishTag = "Clinical Dark",
            StyleCue = "0px直切 · 青色左标尺",
            StyleCueEn = "0px Sharp · Cyan Rule",
            IsDark = true,
            Description = "冷石板检疫控制台、0px 锐利直角、3px 左侧青色标尺与蓝图十字底纹",
            SwatchBase = Frozen(0x0D, 0x10, 0x14),
            SwatchSurface = Frozen(0x16, 0x1D, 0x27),
            SwatchTitleBar = Frozen(0x07, 0x0A, 0x0E),
            SwatchStroke = Frozen(0x3F, 0xB6, 0xC9),
            SwatchBrand = Frozen(0x3F, 0xB6, 0xC9),
            SwatchAccent = Frozen(0xD9, 0xA2, 0x1B),
            SwatchText = Frozen(0xE4, 0xEA, 0xF0),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x00),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(3, 1, 1, 1),
            SwatchShadowOffset = new Thickness(0),
        },
        new ThemePresetInfo
        {
            Id = "Minimal",
            DisplayName = "现代简约",
            EnglishTitle = "Minimalism",
            EnglishTag = "Pure Monochrome",
            StyleCue = "0px纯白 · 极细发丝线",
            StyleCueEn = "0px Pure White · Hairline",
            IsDark = false,
            Description = "极简纯白画布、0px 锐利几何、发丝分隔与纯黑主行动",
            SwatchBase = Frozen(0xFF, 0xFF, 0xFF),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchTitleBar = Frozen(0xFF, 0xFF, 0xFF),
            SwatchStroke = Frozen(0xD4, 0xD4, 0xD4),
            SwatchBrand = Frozen(0x00, 0x00, 0x00),
            SwatchAccent = Frozen(0x11, 0x11, 0x11),
            SwatchText = Frozen(0x11, 0x11, 0x11),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x00),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0),
        },
        new ThemePresetInfo
        {
            Id = "Notion",
            DisplayName = "Notion 暖纸",
            EnglishTitle = "Notion Paper",
            EnglishTag = "Notion Workspace",
            StyleCue = "暖米文档 · 轻柔圆角",
            StyleCueEn = "Warm Paper · Soft Corners",
            IsDark = false,
            Description = "暖白文档工作区、暖灰侧栏激活块与柔和悬浮层次",
            SwatchBase = Frozen(0xFB, 0xFA, 0xF7),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchTitleBar = Frozen(0xFB, 0xFA, 0xF7),
            SwatchStroke = Frozen(0xE6, 0xE4, 0xDE),
            SwatchBrand = Frozen(0x1A, 0x64, 0xD6),
            SwatchAccent = Frozen(0x37, 0x35, 0x2F),
            SwatchText = Frozen(0x37, 0x35, 0x2F),
            SwatchShadow = Frozen(0xD6, 0xD2, 0xC9, 0x60),
            SwatchRadius = new CornerRadius(6),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0, 1, 0, -1),
        },
        new ThemePresetInfo
        {
            Id = "Glass",
            DisplayName = "玻璃拟态",
            EnglishTitle = "Glassmorphism",
            EnglishTag = "Aurora Frosted",
            StyleCue = "极光透卡 · 镜面亮边",
            StyleCueEn = "Aurora Frosted · Specular",
            IsDark = true,
            Description = "深邃极光渐变底、冰透斜向光泽卡与顶左高光镜面边",
            SwatchBase = Frozen(0x0A, 0x10, 0x20),
            SwatchSurface = Frozen(0x18, 0x28, 0x4A),
            SwatchTitleBar = Frozen(0x0D, 0x15, 0x28),
            SwatchStroke = Frozen(0x7D, 0xE3, 0xFF, 0xAA),
            SwatchBrand = Frozen(0x7D, 0xE3, 0xFF),
            SwatchAccent = Frozen(0xC7, 0xA6, 0xFF),
            SwatchText = Frozen(0xF4, 0xF8, 0xFF),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x70),
            SwatchRadius = new CornerRadius(8),
            SwatchBorderThickness = new Thickness(1.5),
            SwatchShadowOffset = new Thickness(0, 2, 0, -2),
        },
        new ThemePresetInfo
        {
            Id = "Brutalism",
            DisplayName = "新粗野",
            EnglishTitle = "Neo-Brutalism",
            EnglishTag = "Poster Bold",
            StyleCue = "2px黑框 · 实心硬影",
            StyleCueEn = "2px Ink · Solid Hard Shadow",
            IsDark = false,
            Description = "暖奶油海报纸、漆黑黄边顶栏、2px 纯黑粗框与实心硬投影",
            SwatchBase = Frozen(0xF4, 0xEE, 0xDF),
            SwatchSurface = Frozen(0xFF, 0xFD, 0xF4),
            SwatchTitleBar = Frozen(0x11, 0x11, 0x11),
            SwatchStroke = Frozen(0x11, 0x11, 0x11),
            SwatchBrand = Frozen(0xD4, 0x14, 0x5A),
            SwatchAccent = Frozen(0xFF, 0xD4, 0x00),
            SwatchText = Frozen(0x11, 0x11, 0x11),
            SwatchShadow = Frozen(0x11, 0x11, 0x11),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(2),
            SwatchShadowOffset = new Thickness(3, 3, -3, -3),
        },
        new ThemePresetInfo
        {
            Id = "Swiss",
            DisplayName = "瑞士排版",
            EnglishTitle = "Swiss International",
            EnglishTag = "Typographic Grid",
            StyleCue = "建筑网格 · 4px瑞士红",
            StyleCueEn = "Arch Grid · 4px Swiss Red",
            IsDark = false,
            Description = "展览白纸与建筑毫米网格、0px 严整直角与 4px 瑞士红结构边条",
            SwatchBase = Frozen(0xF7, 0xF5, 0xEF),
            SwatchSurface = Frozen(0xFF, 0xFF, 0xFF),
            SwatchTitleBar = Frozen(0xF7, 0xF5, 0xEF),
            SwatchStroke = Frozen(0x11, 0x11, 0x11),
            SwatchBrand = Frozen(0xD5, 0x00, 0x00),
            SwatchAccent = Frozen(0x00, 0x47, 0xBB),
            SwatchText = Frozen(0x11, 0x11, 0x11),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x00),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(3, 1, 1, 1),
            SwatchShadowOffset = new Thickness(0),
        },
        new ThemePresetInfo
        {
            Id = "Editorial",
            DisplayName = "杂志编辑",
            EnglishTitle = "Editorial Print",
            EnglishTag = "Serif Broadsheet",
            StyleCue = "全衬线 · 报刊双栏线",
            StyleCueEn = "All Serif · Editorial Rules",
            IsDark = false,
            Description = "Noto Serif SC 衬线排印、无盒化报刊栏线、暖宣纸与酒红刊头",
            SwatchBase = Frozen(0xF4, 0xEE, 0xDF),
            SwatchSurface = Frozen(0xFB, 0xF6, 0xEA),
            SwatchTitleBar = Frozen(0xF4, 0xEE, 0xDF),
            SwatchStroke = Frozen(0x7A, 0x1F, 0x2B),
            SwatchBrand = Frozen(0x7A, 0x1F, 0x2B),
            SwatchAccent = Frozen(0x2B, 0x1A, 0x16),
            SwatchText = Frozen(0x2B, 0x1A, 0x16),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x00),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(0, 2, 0, 1),
            SwatchShadowOffset = new Thickness(0),
        },
        new ThemePresetInfo
        {
            Id = "Terminal",
            DisplayName = "终端极客",
            EnglishTitle = "CRT Terminal",
            EnglishTag = "Phosphor Console",
            StyleCue = "全等宽 · 磷光扫描线",
            StyleCueEn = "Monospace · Phosphor CRT",
            IsDark = true,
            Description = "经典 CRT 墨黑终端、Cascadia Mono 全等宽排印与磷光绿扫描线",
            SwatchBase = Frozen(0x02, 0x08, 0x04),
            SwatchSurface = Frozen(0x06, 0x14, 0x0A),
            SwatchTitleBar = Frozen(0x03, 0x10, 0x08),
            SwatchStroke = Frozen(0x39, 0xFF, 0x88),
            SwatchBrand = Frozen(0x39, 0xFF, 0x88),
            SwatchAccent = Frozen(0xD7, 0xFF, 0x5A),
            SwatchText = Frozen(0xC8, 0xFF, 0xD2),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x00),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0),
        },
        new ThemePresetInfo
        {
            Id = "Wabisabi",
            DisplayName = "日式侘寂",
            EnglishTitle = "Wabi-sabi",
            EnglishTag = "Organic Washi",
            StyleCue = "和纸双框 · 陶土枯墨",
            StyleCueEn = "Washi Frame · Terracotta",
            IsDark = false,
            Description = "和纸亚麻织纹、12px 柔角叠纸内框、衬线标题与低刺激枯墨陶土",
            SwatchBase = Frozen(0xE9, 0xE2, 0xD3),
            SwatchSurface = Frozen(0xF1, 0xEB, 0xDD),
            SwatchTitleBar = Frozen(0xDC, 0xD3, 0xC1),
            SwatchStroke = Frozen(0x8A, 0x80, 0x6F),
            SwatchBrand = Frozen(0x7C, 0x4F, 0x3C),
            SwatchAccent = Frozen(0x4F, 0x5D, 0x4C),
            SwatchText = Frozen(0x3A, 0x35, 0x2E),
            SwatchShadow = Frozen(0xC9, 0xBE, 0xA8, 0x70),
            SwatchRadius = new CornerRadius(7),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0, 1, 0, -1),
        },
        new ThemePresetInfo
        {
            Id = "ArtDeco",
            DisplayName = "装饰艺术",
            EnglishTitle = "Art Deco Gatsby",
            EnglishTag = "Gilded Geometry",
            StyleCue = "午夜蓝金 · 双线菱格",
            StyleCueEn = "Midnight Gold · Art Deco",
            IsDark = true,
            Description = "盖茨比午夜蓝宝底、香槟鎏金双线几何框、衬线标题与菱格纹样",
            SwatchBase = Frozen(0x09, 0x13, 0x26),
            SwatchSurface = Frozen(0x11, 0x21, 0x3E),
            SwatchTitleBar = Frozen(0x06, 0x0C, 0x18),
            SwatchStroke = Frozen(0xD4, 0xAF, 0x5A),
            SwatchBrand = Frozen(0xF0, 0xCF, 0x7B),
            SwatchAccent = Frozen(0x78, 0xD8, 0xFF),
            SwatchText = Frozen(0xF7, 0xEE, 0xD6),
            SwatchShadow = Frozen(0x02, 0x05, 0x0E, 0xB8),
            SwatchRadius = new CornerRadius(2),
            SwatchBorderThickness = new Thickness(1.5),
            SwatchShadowOffset = new Thickness(0, 2, 0, -2),
        },
        new ThemePresetInfo
        {
            Id = "Cyberpunk",
            DisplayName = "赛博朋克",
            EnglishTitle = "Cyberpunk HUD",
            EnglishTag = "Neon Tactical",
            StyleCue = "青框品红影 · 战术网格",
            StyleCueEn = "Neon Cyan · Magenta Offset",
            IsDark = true,
            Description = "深渊夜城 HUD、电光青 1.5px 边框配品红霓虹错位底板与战术微网格",
            SwatchBase = Frozen(0x08, 0x0B, 0x14),
            SwatchSurface = Frozen(0x10, 0x17, 0x27),
            SwatchTitleBar = Frozen(0x03, 0x05, 0x0A),
            SwatchStroke = Frozen(0x00, 0xE5, 0xFF),
            SwatchBrand = Frozen(0xFF, 0x2B, 0xD6),
            SwatchAccent = Frozen(0x00, 0xE5, 0xFF),
            SwatchText = Frozen(0xEA, 0xFB, 0xFF),
            SwatchShadow = Frozen(0xFF, 0x2B, 0xD6, 0xCC),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(1.5),
            SwatchShadowOffset = new Thickness(2, 2, -2, -2),
        },
        new ThemePresetInfo
        {
            Id = "RetroOs",
            DisplayName = "复古桌面",
            EnglishTitle = "Retro OS 95",
            EnglishTag = "Classic Bevel UI",
            StyleCue = "深蓝顶栏 · 3D灰斜面",
            StyleCueEn = "Navy Bar · 3D Bevel Gray",
            IsDark = false,
            Description = "原汁原味 Win95 深蓝白字标题栏、青绿抖动桌底与 2px 3D 斜面灰窗体",
            SwatchBase = Frozen(0x9A, 0xC0, 0xC0),
            SwatchSurface = Frozen(0xD4, 0xD0, 0xC8),
            SwatchTitleBar = Frozen(0x00, 0x00, 0x80),
            SwatchStroke = Frozen(0x40, 0x40, 0x40),
            SwatchBrand = Frozen(0x00, 0x00, 0x80),
            SwatchAccent = Frozen(0x00, 0x4D, 0x4D),
            SwatchText = Frozen(0x00, 0x00, 0x00),
            SwatchShadow = Frozen(0x00, 0x00, 0x00, 0x66),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(2),
            SwatchShadowOffset = new Thickness(2, 2, -2, -2),
        },
        new ThemePresetInfo
        {
            Id = "Braun",
            DisplayName = "博朗功能",
            EnglishTitle = "Braun Rams",
            EnglishTag = "Industrial Hi-Fi",
            StyleCue = "炭黑仪表 · 铝灰橙点",
            StyleCueEn = "Matte Aluminum · Orange Dot",
            IsDark = false,
            Description = "迪特·拉姆斯德国收音机质感：深炭仪表顶条、哑光铝灰机身与扬声器点阵",
            SwatchBase = Frozen(0xD9, 0xD5, 0xCC),
            SwatchSurface = Frozen(0xE4, 0xE1, 0xDA),
            SwatchTitleBar = Frozen(0x25, 0x26, 0x29),
            SwatchStroke = Frozen(0x77, 0x74, 0x6D),
            SwatchBrand = Frozen(0xFF, 0x5A, 0x1F),
            SwatchAccent = Frozen(0x1F, 0x20, 0x22),
            SwatchText = Frozen(0x1F, 0x20, 0x22),
            SwatchShadow = Frozen(0x9E, 0x9A, 0x92, 0x80),
            SwatchRadius = new CornerRadius(4),
            SwatchBorderThickness = new Thickness(1),
            SwatchShadowOffset = new Thickness(0, 1, 0, -1),
        },
        new ThemePresetInfo
        {
            Id = "Risograph",
            DisplayName = "孔版印刷",
            EnglishTitle = "Risograph Zine",
            EnglishTag = "Duotone Print",
            StyleCue = "钴蓝粗框 · 珊瑚错版影",
            StyleCueEn = "Cobalt Frame · Coral Offset",
            IsDark = false,
            Description = "手工孔版印刷独立画册：暖棉纸、2px 钴蓝粗框、珊瑚红错版套印硬影与半调网点",
            SwatchBase = Frozen(0xF3, 0xE9, 0xD2),
            SwatchSurface = Frozen(0xFB, 0xF4, 0xE4),
            SwatchTitleBar = Frozen(0x1F, 0x3F, 0xA8),
            SwatchStroke = Frozen(0x1F, 0x3F, 0xA8),
            SwatchBrand = Frozen(0x1F, 0x3F, 0xA8),
            SwatchAccent = Frozen(0xFF, 0x6B, 0x5E),
            SwatchText = Frozen(0x1B, 0x2A, 0x6B),
            SwatchShadow = Frozen(0xFF, 0x6B, 0x5E),
            SwatchRadius = new CornerRadius(0),
            SwatchBorderThickness = new Thickness(2),
            SwatchShadowOffset = new Thickness(3, 3, -3, -3),
        },
        new ThemePresetInfo
        {
            Id = "Clay",
            DisplayName = "黏土拟态",
            EnglishTitle = "Claymorphism",
            EnglishTag = "Soft Tactile",
            StyleCue = "22px膨润 · 薰衣草软垫",
            StyleCueEn = "22px Pill · Soft Lavender",
            IsDark = false,
            Description = "薰衣草软彩画布、20px 膨润大圆角与奶油高光/暖灰厚枕边立体软垫",
            SwatchBase = Frozen(0xE9, 0xE4, 0xF5),
            SwatchSurface = Frozen(0xF6, 0xF3, 0xFC),
            SwatchTitleBar = Frozen(0xE9, 0xE4, 0xF5),
            SwatchStroke = Frozen(0xC4, 0xB8, 0xE0),
            SwatchBrand = Frozen(0x62, 0x46, 0xCF),
            SwatchAccent = Frozen(0xB2, 0x3A, 0x6F),
            SwatchText = Frozen(0x33, 0x2B, 0x52),
            SwatchShadow = Frozen(0xBE, 0xB2, 0xD8),
            SwatchRadius = new CornerRadius(11),
            SwatchBorderThickness = new Thickness(1.5),
            SwatchShadowOffset = new Thickness(0, 3, 0, -3),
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
