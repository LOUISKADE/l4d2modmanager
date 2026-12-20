using L4D2Mods.Core.Mods;
using Xunit;

namespace L4D2Mods.Tests;

/// <summary>纯本地 L4D2 效果辨认与对象标注引擎测试（零 AI 依赖）。</summary>
public sealed class ModEffectAnalyzerTests
{
    [Fact]
    public void Identifies_survivor_model_and_texture_replacement()
    {
        var paths = new[]
        {
            "models/survivors/survivor_gambler.mdl",
            "models/weapons/arms/v_arms_gambler_new.mdl",
            "materials/models/survivors/gambler/gambler_body.vtf",
            "materials/vgui/s_panel_gambler.vmt",
        };

        var analysis = ModEffectAnalyzer.Analyze(paths);

        Assert.Contains("尼克 (Nick)", analysis.EffectSubtitle);
        Assert.Contains(analysis.Annotations, a => a.TargetObject == "尼克 (Nick)" && a.AssetKind.Contains("模型"));
        Assert.Contains(analysis.Annotations, a => a.TargetObject == "角色状态栏头像");
    }

    [Fact]
    public void Identifies_weapon_and_medkit_with_script()
    {
        var paths = new[]
        {
            "models/w_models/weapons/w_eq_medkit.mdl",
            "materials/models/w_models/eq_medkit/w_eq_medkit.vtf",
            "scripts/vscripts/custom_heal.nut",
        };

        var analysis = ModEffectAnalyzer.Analyze(paths);

        Assert.Contains("VScript 玩法逻辑", analysis.EffectSubtitle);
        Assert.Contains("医疗包", analysis.EffectSubtitle);
        Assert.Contains(analysis.Annotations, a => a.TargetObject == "医疗包" && a.AssetKind.Contains("3D 模型") && a.AssetKind.Contains("贴图材质"));
    }

    [Fact]
    public void Describes_conflict_path_in_plain_chinese()
    {
        Assert.Equal("同时修改了【AK-47 步枪】的模型", ModEffectAnalyzer.DescribeConflictPath("models/v_models/v_rifle_ak47.mdl"));
        Assert.Equal("同时修改了【医疗包】的贴图材质", ModEffectAnalyzer.DescribeConflictPath("materials/models/w_models/eq_medkit/medkit.vtf"));
        Assert.Equal("同时修改了【坦克 (Tank)】的背景音乐", ModEffectAnalyzer.DescribeConflictPath("sound/music/tank/tank.wav"));
    }

    [Fact]
    public void Propane_and_oxygen_tanks_are_items_not_tank_infected()
    {
        var propane = ModEffectAnalyzer.Analyze(new[] { "models/props_junk/propanetank001a.mdl" });
        var oxygen = ModEffectAnalyzer.Analyze(new[] { "models/props_junk/oxygentank01.mdl" });

        Assert.Equal("煤气罐", Assert.Single(propane.Annotations).TargetObject);
        Assert.Equal("氧气瓶", Assert.Single(oxygen.Annotations).TargetObject);
    }

    [Fact]
    public void Switch_and_mechanical_props_do_not_match_embedded_witch_or_mechanic_tokens()
    {
        var sw = ModEffectAnalyzer.Analyze(new[] { "models/props_c17/switch001a.mdl" });
        var arm = ModEffectAnalyzer.Analyze(new[] { "models/props_equipment/mechanical_arm.mdl" });

        Assert.DoesNotContain(sw.Annotations, a => a.TargetObject.Contains("女巫"));
        Assert.DoesNotContain(arm.Annotations, a => a.TargetObject.Contains("埃利斯"));
    }

    [Fact]
    public void Vgui_hud_rule_wins_over_generic_hud_token()
    {
        var analysis = ModEffectAnalyzer.Analyze(new[] { "materials/vgui/hud/icon_medkit.vmt" });

        var annotation = Assert.Single(analysis.Annotations);
        Assert.Equal("HUD 图标", annotation.TargetObject);
    }

    [Fact]
    public void Detects_conflict_object_for_weapons_survivors_props_sound_cache_and_unmatched()
    {
        // 武器与近战
        Assert.Equal("AK-47 步枪", ModEffectAnalyzer.DetectConflictObject(@"models\v_models\v_rifle_ak47.mdl"));
        Assert.Equal("武士刀", ModEffectAnalyzer.DetectConflictObject("sound/weapons/katana/katana_swing.wav"));
        // 幸存者与特感
        Assert.Equal("尼克 (Nick)", ModEffectAnalyzer.DetectConflictObject("models/survivors/survivor_gambler.mdl"));
        Assert.Equal("坦克 (Tank)", ModEffectAnalyzer.DetectConflictObject("sound/music/tank/tank.wav"));
        // 道具与特例（含 tvanimstatic 与词边界防误判）
        Assert.Equal("煤气罐", ModEffectAnalyzer.DetectConflictObject("models/props_junk/propanetank001a.mdl"));
        Assert.Equal("电视机道具", ModEffectAnalyzer.DetectConflictObject("materials/models/props_interiors/tvanimstatic.vmt"));
        Assert.Equal("医疗包", ModEffectAnalyzer.DetectConflictObject("materials/vgui/hud/icon_medkit.vmt"));
        Assert.Equal("HUD 图标", ModEffectAnalyzer.DetectConflictObject("materials/vgui/hud/icon_generic.vmt"));
        // 无害音频缓存与无匹配路径一律返回 null
        Assert.Null(ModEffectAnalyzer.DetectConflictObject("sound/sound.cache"));
        Assert.Null(ModEffectAnalyzer.DetectConflictObject("models/props_c17/switch001a.mdl"));
        Assert.Null(ModEffectAnalyzer.DetectConflictObject("models/props_equipment/mechanical_arm.mdl"));
        Assert.Null(ModEffectAnalyzer.DetectConflictObject("scripts/vscripts/director_base.nut"));
        Assert.Null(ModEffectAnalyzer.DetectConflictObject(string.Empty));
        Assert.Null(ModEffectAnalyzer.DetectConflictObject(null));
    }
}
