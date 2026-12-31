using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Core.Mods;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Desktop.ViewModels;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Diagnostics;
using L4D2Mods.Infrastructure.Persistence;
using L4D2Mods.Infrastructure.Profiles;
using L4D2Mods.Infrastructure.Scanning;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using L4D2Mods.Infrastructure.Watching;
using Xunit;

namespace L4D2Mods.Desktop.Tests;

/// <summary>
/// v3.0 Phase 1 W3 专属测试套件：
/// 1) <see cref="ConflictSubjectKey"/>（≥20 真实路径样例、G3 优先 + 正则兜底 + 无害 sound.cache 隔离 + 未知提供者集合隔离）；
/// 2) 冲突混搭矩阵端到端（3 方 AK-47 真实临时 VPK、占位格「—」、BlockedLogic 禁用、SafeCosmetic 免弹窗立即生效、
///    ModelCaution 确认默认焦点=Primary、实接 G1 <c>ConflictOverrideService.RemoveRules</c> 单条撤销、
///    IsGameRunning 锁定、来源 MOD 待停用警告与 G5 源 VPK 缺失警告）；
/// 3) 方案切换草稿化（B3 §6.10：<c>SwitchProfileToDraftCommand</c>、<c>PendingProfile</c>/<c>PendingProfileDiverged</c>/<c>ActiveProfileId</c>）；
/// 4) <see cref="ConfirmDialogViewModel"/>、<see cref="CommandPaletteViewModel"/> 与 <see cref="MainViewModel.CloseTopModal"/> 优先级；
/// 5) <see cref="IDialogService"/> / <see cref="IShellService"/> / <see cref="IFileDialogService"/> 接缝与 B4 后台同步失败状态胶囊。
/// 全程仅操作临时目录，绝不触碰真实游戏目录、真实 Steam 库或真实用户数据目录。
/// </summary>
public sealed class ViewModelSeamsAndMixMatrixTests
{
    // ==================== 1. ConflictSubjectKey (≥20 真实样例) ====================

    [Theory]
    [InlineData("models/v_models/v_rifle_ak47.mdl", "AK-47 步枪")]
    [InlineData("sound/weapons/ak47/gunfire/ak47_fire.wav", "AK-47 步枪")]
    [InlineData("materials/models/weapons/ak47/ak47_body.vmt", "AK-47 步枪")]
    [InlineData("scripts/vscripts/ak47_recoil.nut", "AK-47 步枪")]
    [InlineData("models/v_models/v_rifle_m16a2.mdl", "M16 步枪")]
    [InlineData("models/v_models/v_m60.mdl", "M60 重机枪")]
    [InlineData("models/v_models/v_pumpshotgun.mdl", "木喷 (泵动霰弹枪)")]
    [InlineData("models/v_models/v_sniper_awp.mdl", "AWP 狙击枪")]
    [InlineData("models/v_models/v_desert_eagle.mdl", "马格南 (沙漠之鹰)")]
    [InlineData("models/weapons/melee/v_katana.mdl", "武士刀")]
    [InlineData("models/weapons/melee/v_crowbar.mdl", "撬棍")]
    [InlineData("models/survivors/survivor_gambler.mdl", "尼克 (Nick)")]
    [InlineData("models/survivors/survivor_producer.mdl", "罗谢尔 (Rochelle)")]
    [InlineData("models/survivors/survivor_coach.mdl", "教练 (Coach)")]
    [InlineData("models/survivors/survivor_mechanic.mdl", "埃利斯 (Ellis)")]
    [InlineData("models/survivors/survivor_namvet.mdl", "比尔 (Bill)")]
    [InlineData("models/survivors/survivor_teenangst.mdl", "佐伊 (Zoey)")]
    [InlineData("models/infected/hulk.mdl", "坦克 (Tank)")]
    [InlineData("sound/music/tank/tank.wav", "坦克 (Tank)")]
    [InlineData("models/infected/witch.mdl", "女巫 (Witch)")]
    [InlineData("models/infected/hunter.mdl", "Hunter")]
    [InlineData("models/w_models/weapons/w_eq_medkit.mdl", "医疗包")]
    [InlineData("models/w_models/weapons/w_eq_pipebomb.mdl", "土制炸弹")]
    [InlineData("materials/models/props_interiors/tvanimstatic.vmt", "电视机道具")]
    public void ConflictSubjectKey_resolves_24_real_l4d2_paths_via_g3_detector(string entryPath, string expectedLabel)
    {
        var summary = ModEffectAnalyzer.DescribeConflictPath(entryPath);
        var subject = ConflictSubjectKey.Resolve(entryPath, summary, new[] { "workshop:1", "workshop:2" });

        Assert.False(subject.IsFallbackOther);
        Assert.Equal(expectedLabel, subject.DisplayName);
        Assert.Equal($"obj:{expectedLabel}", subject.Key);
    }

    [Fact]
    public void ConflictSubjectKey_collapses_all_ak47_categories_into_single_subject_and_isolates_unknown_provider_sets()
    {
        var modelKey = ConflictSubjectKey.Resolve("models/v_models/v_rifle_ak47.mdl", null, new[] { "a", "c" });
        var soundKey = ConflictSubjectKey.Resolve("sound/weapons/ak47/gunfire/ak47_fire.wav", null, new[] { "a", "b" });
        var matKey = ConflictSubjectKey.Resolve("materials/models/weapons/ak47/ak47_body.vmt", null, new[] { "a", "c" });
        var scriptKey = ConflictSubjectKey.Resolve("scripts/vscripts/ak47_recoil.nut", null, new[] { "a", "b" });

        Assert.Equal(modelKey.Key, soundKey.Key);
        Assert.Equal(modelKey.Key, matKey.Key);
        Assert.Equal(modelKey.Key, scriptKey.Key);

        // 兜底正则：未知路径但 PlainSummary 包含【对象名】时正确提取
        var regexFallback = ConflictSubjectKey.Resolve(
            "materials/custom_pack/mystery_prop.vmt",
            "同时修改了【自定义安全屋海报】的贴图材质",
            new[] { "a", "b" });
        Assert.False(regexFallback.IsFallbackOther);
        Assert.Equal("自定义安全屋海报", regexFallback.DisplayName);

        // 无对象名且无法命中规则时，按规范化提供者集合隔离（不同提供者组合绝不混聚）
        var otherAB1 = ConflictSubjectKey.Resolve("materials/custom/foo.vmt", "同时修改了贴图材质", new[] { "mod:b", "mod:a" });
        var otherAB2 = ConflictSubjectKey.Resolve("materials/custom/bar.vmt", "同时修改了贴图材质", new[] { "mod:a", "mod:b" });
        var otherCD = ConflictSubjectKey.Resolve("materials/custom/baz.vmt", "同时修改了贴图材质", new[] { "mod:c", "mod:d" });

        Assert.True(otherAB1.IsFallbackOther);
        Assert.Equal("其它资源", otherAB1.DisplayName);
        Assert.Equal(otherAB1.Key, otherAB2.Key);
        Assert.NotEqual(otherAB1.Key, otherCD.Key);

        // sound/sound.cache 在 G3 返回 null，不映射为具名对象
        Assert.Null(ModEffectAnalyzer.DetectConflictObject("sound/sound.cache"));
    }

    // ==================== 2. Mix Matrix + Tiered Override + Real G1 RemoveRules ====================

    [Fact]
    public async Task Same_content_toggle_reveals_both_providers_without_adding_actionable_conflicts()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        const string path = "materials/x.vmt";
        var shared = new Dictionary<string, byte[]> { [path] = "UnlitGeneric { }"u8.ToArray() };
        VpkPatchWriter.WriteVpk1(env.ModAVpkPath, shared);
        VpkPatchWriter.WriteVpk1(env.ModBVpkPath, shared);
        var vm = env.ViewModel;
        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
        Assert.Empty(vm.FilteredConflictSubjects);
        foreach (var show in new[] { true, false, true })
        {
            vm.ShowSameContentConflicts = show;
            Assert.Equal(0, vm.ConflictPathCount);
            if (!show)
            {
                Assert.Empty(vm.FilteredConflictSubjects);
                continue;
            }
            var subject = Assert.Single(vm.FilteredConflictSubjects);
            var row = Assert.Single(subject.Rows);
            Assert.True(row.Conflict.SameContent);
            Assert.Equal(path, row.Conflict.EntryPath);
            Assert.Equal(new[] { env.ModAKey, env.ModBKey }.Order(), subject.Columns.Select(c => c.StableKey).Order());
        }
    }

    [Fact]
    public async Task MixMatrix_3way_ak47_builds_placeholders_blocks_logic_collapses_benign_and_executes_tiered_patch_and_g1_undo()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;

        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

        // 1) 无害 sound/sound.cache 折叠到 BenignConflictCount，不进入混搭矩阵行组
        Assert.True(vm.BenignConflictCount >= 1);
        Assert.True(vm.HasBenignConflicts);
        Assert.Single(vm.ConflictSubjects);

        var ak = vm.ConflictSubjects[0];
        Assert.Equal("AK-47 步枪", ak.Title);
        Assert.Equal(3, ak.ColumnCount);
        Assert.False(ak.NeedsHorizontalScroll);
        Assert.Equal(4, ak.Rows.Count); // models, materials, sound, scripts

        var modelRow = Assert.Single(ak.Rows, r => r.TopLevel == "models");
        var matRow = Assert.Single(ak.Rows, r => r.TopLevel == "materials");
        var soundRow = Assert.Single(ak.Rows, r => r.TopLevel == "sound");
        var scriptRow = Assert.Single(ak.Rows, r => r.TopLevel == "scripts");

        // 未决文案精确锁定
        Assert.Equal("未指定 · 由加载顺序决定", soundRow.StatusSummaryText);

        // 2) 占位格「—」：Mod B 不含 models/materials，Mod C 不含 sound/scripts
        var modelCellB = Assert.Single(modelRow.Cells, c => c.ProviderStableKey == env.ModBKey);
        Assert.True(modelCellB.IsPlaceholder);
        Assert.Equal("—", modelCellB.StatusText);
        Assert.False(modelCellB.CanSelect);

        var soundCellC = Assert.Single(soundRow.Cells, c => c.ProviderStableKey == env.ModCKey);
        Assert.True(soundCellC.IsPlaceholder);
        Assert.Equal("—", soundCellC.StatusText);
        Assert.False(soundCellC.CanSelect);

        // 3) BlockedLogic（scripts）禁止混盖
        Assert.True(scriptRow.IsBlockedLogic);
        Assert.All(scriptRow.Cells, cell => Assert.False(cell.CanSelect));

        // 4) SafeCosmetic（sound）免确认弹窗立即写入，并产出 LatestPatchReceipt 与 ActivityLog
        await vm.RequestOverridePatchForAsync(soundRow.Conflict, env.ModBKey);

        Assert.Empty(env.Dialog.Requests);
        Assert.Equal(1, vm.ActiveOverrideRuleCount);
        Assert.NotNull(vm.LatestPatchReceipt);
        Assert.Equal("AK-47 步枪", vm.LatestPatchReceipt!.SubjectTitle);
        Assert.Contains(env.Activity.Items, a => a.Kind == ActivityKind.Patch);

        var updatedAk = Assert.Single(vm.ConflictSubjects);
        var updatedSoundRow = Assert.Single(updatedAk.Rows, r => r.TopLevel == "sound");
        Assert.True(updatedSoundRow.IsOverridden);
        Assert.True(updatedSoundRow.CanUndoRule);
        Assert.True(Assert.Single(updatedSoundRow.Cells, c => c.ProviderStableKey == env.ModBKey).IsWinner);

        // 5) ModelCaution（models）必须触发确认弹窗，且默认焦点 = Primary（非破坏性）
        var updatedModelRow = Assert.Single(updatedAk.Rows, r => r.TopLevel == "models");
        env.Dialog.Responder = _ => ConfirmResult.Cancel;
        await vm.RequestOverridePatchForAsync(updatedModelRow.Conflict, env.ModCKey);

        Assert.Single(env.Dialog.Requests);
        Assert.False(env.Dialog.Requests[0].IsDestructive);
        Assert.Equal(ConfirmDefaultFocus.Primary, env.Dialog.Requests[0].EffectiveDefaultFocus);
        Assert.Equal(1, vm.ActiveOverrideRuleCount); // 取消未写入

        env.Dialog.Responder = _ => ConfirmResult.Primary;
        await vm.RequestOverridePatchForAsync(updatedModelRow.Conflict, env.ModCKey);

        Assert.Equal(2, env.Dialog.Requests.Count);
        Assert.Equal(2, vm.ActiveOverrideRuleCount);

        var bothPatchedAk = Assert.Single(vm.ConflictSubjects);
        var patchedSound = Assert.Single(bothPatchedAk.Rows, r => r.TopLevel == "sound");
        var patchedModel = Assert.Single(bothPatchedAk.Rows, r => r.TopLevel == "models");
        Assert.True(patchedSound.IsOverridden);
        Assert.True(patchedModel.IsOverridden);
        Assert.True(Assert.Single(patchedModel.Cells, c => c.ProviderStableKey == env.ModCKey).IsWinner);

        // 6) 实接 G1 ConflictOverrideService.RemoveRules：仅撤销 sound 规则，保留 models 规则
        await vm.RemoveOverrideRuleAsync(patchedSound.Conflict);

        Assert.Equal(1, vm.ActiveOverrideRuleCount);
        Assert.Null(vm.LatestPatchReceipt);

        var afterUndoAk = Assert.Single(vm.ConflictSubjects);
        var soundAfterUndo = Assert.Single(afterUndoAk.Rows, r => r.TopLevel == "sound");
        var modelAfterUndo = Assert.Single(afterUndoAk.Rows, r => r.TopLevel == "models");
        Assert.False(soundAfterUndo.IsOverridden);
        Assert.True(modelAfterUndo.IsOverridden);
        Assert.True(Assert.Single(modelAfterUndo.Cells, c => c.ProviderStableKey == env.ModCKey).IsWinner);
        Assert.Contains(env.Activity.Items, a => a.Kind == ActivityKind.PatchClear);

        vm.ShutdownOnExit();
    }

    [Fact]
    public async Task MixMatrix_enforces_game_running_lock_disabled_winner_draft_hint_and_g5_missing_source_warning()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;

        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

        // 先给 sound 打上 Mod B 补丁（SafeCosmetic）
        var initialSound = Assert.Single(vm.ConflictSubjects[0].Rows, r => r.TopLevel == "sound");
        await vm.RequestOverridePatchForAsync(initialSound.Conflict, env.ModBKey);
        Assert.Equal(1, vm.ActiveOverrideRuleCount);

        // 1) IsGameRunning = true：所有单元格与单条撤销均锁定，写入被拦截
        vm.IsGameRunning = true;
        var lockedAk = Assert.Single(vm.ConflictSubjects);
        var lockedSoundRow = Assert.Single(lockedAk.Rows, r => r.TopLevel == "sound");
        Assert.False(lockedSoundRow.CanUndoRule);
        Assert.All(lockedAk.Rows.SelectMany(r => r.Cells), cell => Assert.False(cell.CanSelect));

        var lockedMatRow = Assert.Single(lockedAk.Rows, r => r.TopLevel == "materials");
        await vm.RequestOverridePatchForAsync(lockedMatRow.Conflict, env.ModCKey);
        Assert.Equal(1, vm.ActiveOverrideRuleCount); // 仍为 1，未写入

        // 2) 游戏停止后，把胜出方 Mod B 在草稿中停用：
        //    - sound 胜出格提示「来源 MOD 待停用（补丁副本仍生效）」
        //    - 待停用列不再允许作为其它行的新胜出方
        vm.IsGameRunning = false;
        var modB = Assert.Single(vm.FilteredMods, m => m.StableKey == env.ModBKey);
        modB.DraftEnabled = false;

        var draftDisabledAk = Assert.Single(vm.ConflictSubjects);
        var draftDisabledSoundRow = Assert.Single(draftDisabledAk.Rows, r => r.TopLevel == "sound");
        var draftDisabledWinnerCell = Assert.Single(draftDisabledSoundRow.Cells, c => c.ProviderStableKey == env.ModBKey);
        Assert.True(draftDisabledWinnerCell.IsWinner);
        Assert.True(draftDisabledWinnerCell.IsSourceDisabledDraft);
        Assert.True(draftDisabledWinnerCell.HasWarning);
        Assert.Contains("来源 MOD 待停用（补丁副本仍生效）", draftDisabledWinnerCell.StatusText);
        Assert.Equal(Tone.Pending, draftDisabledWinnerCell.CellTone);
        Assert.True(draftDisabledSoundRow.HasDisabledWinnerWarning);

        // 3) G5：删除 Mod B 源 VPK 文件后重建矩阵，触发 HasMissingOverrideSourceWarning 与单元格 IsMissingSourceVpk
        File.Delete(env.ModBVpkPath);
        vm.RebuildConflictSubjects(allowReorder: false);

        Assert.True(vm.HasMissingOverrideSourceWarning);
        var missingSourceAk = Assert.Single(vm.ConflictSubjects);
        var missingSourceSoundRow = Assert.Single(missingSourceAk.Rows, r => r.TopLevel == "sound");
        var missingSourceWinnerCell = Assert.Single(missingSourceSoundRow.Cells, c => c.ProviderStableKey == env.ModBKey);
        Assert.True(missingSourceWinnerCell.IsMissingSourceVpk);
        Assert.Contains("源 VPK 已缺失", missingSourceWinnerCell.StatusText);

        vm.ShutdownOnExit();
    }

    // ==================== 3. Profile Switch Draft-First (B3 §6.10) ====================

    [Fact]
    public async Task SwitchProfileToDraft_stages_pending_profile_tracks_divergence_and_commits_on_apply()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;

        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
        var diskBefore = await File.ReadAllTextAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken);

        var profile = Assert.Single(vm.Profiles, p => p.Id == "profile-min");
        vm.SwitchProfileToDraftCommand.Execute(profile);

        // 切换走草稿：不立即写磁盘，PendingProfile 生效，方案卡高亮待应用目标
        Assert.Equal(profile, vm.PendingProfile);
        Assert.True(vm.HasPendingProfile);
        Assert.False(vm.PendingProfileDiverged);
        Assert.True(vm.HasPendingChanges);
        Assert.Equal(diskBefore, await File.ReadAllTextAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken));
        Assert.True(Assert.Single(vm.ProfileCards, c => c.Profile.Id == "profile-min").IsPendingTarget);

        // 手动修改任一 MOD 草稿 -> 标记 PendingProfileDiverged
        var modC = Assert.Single(vm.FilteredMods, m => m.StableKey == env.ModCKey);
        modC.DraftEnabled = !modC.DraftEnabled;
        Assert.True(vm.PendingProfileDiverged);
        Assert.Contains("含手动调整", vm.PendingProfileBannerText);

        // 放弃草稿 -> 清空 PendingProfile 与待应用计数
        vm.DiscardDraftCommand.Execute(null);
        Assert.Null(vm.PendingProfile);
        Assert.False(vm.PendingProfileDiverged);
        Assert.False(vm.HasPendingChanges);

        // 再次切回目标方案并真正应用 -> 提交 ActiveProfileId、清空 PendingProfile 并落盘 addonlist.txt
        vm.SwitchProfileToDraftCommand.Execute(profile);
        await vm.ApplyDraftCommand.ExecuteAsync(null);

        Assert.Equal("profile-min", vm.ActiveProfileId);
        Assert.Null(vm.PendingProfile);
        Assert.False(vm.HasPendingChanges);
        Assert.Contains(env.Activity.Items, a => a.Kind == ActivityKind.Profile);

        var diskAfter = await File.ReadAllTextAsync(env.Installation.AddonListPath, TestContext.Current.CancellationToken);
        Assert.NotEqual(diskBefore, diskAfter);

        vm.ShutdownOnExit();
    }

    // ==================== 4. ConfirmDialog, CommandPalette & CloseTopModal ====================

    [Fact]
    public async Task ConfirmDialogViewModel_enforces_default_focus_and_supports_three_way_options()
    {
        var ct = TestContext.Current.CancellationToken;
        var confirm = new ConfirmDialogViewModel();

        // 破坏性操作默认焦点必须为 Cancel
        var destructiveTask = confirm.ShowAsync(new ConfirmRequest
        {
            Title = "危险删除",
            Message = "确定删除方案？",
            IsDestructive = true,
        }, ct);

        Assert.True(confirm.IsOpen);
        Assert.Equal(ConfirmDefaultFocus.Cancel, confirm.DefaultFocus);
        Assert.Equal(Tone.Danger, confirm.Tone);
        Assert.False(confirm.HasSecondaryButton);

        confirm.CancelCommand.Execute(null);
        Assert.Equal(ConfirmResult.Cancel, await destructiveTask);
        Assert.False(confirm.IsOpen);

        // 非破坏性操作默认焦点必须为 Primary，且支持三选项 Secondary
        var threeWayTask = confirm.ShowAsync(new ConfirmRequest
        {
            Title = "启动前确认",
            Message = "尚有草稿待应用",
            PrimaryButtonText = "应用并启动",
            SecondaryButtonText = "直接启动",
            CancelButtonText = "取消",
            IsDestructive = false,
            Tone = Tone.Pending,
        }, ct);

        Assert.True(confirm.IsOpen);
        Assert.Equal(ConfirmDefaultFocus.Primary, confirm.DefaultFocus);
        Assert.True(confirm.HasSecondaryButton);

        confirm.ConfirmSecondaryCommand.Execute(null);
        Assert.Equal(ConfirmResult.Secondary, await threeWayTask);
        Assert.False(confirm.IsOpen);
    }

    [Fact]
    public async Task CommandPalette_filters_entries_executes_selection_and_CloseTopModal_peels_layers_in_priority_order()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;
        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

        // 1) 命令面板检索并执行跳转到目标 MOD
        vm.SearchText = "definitely-no-match";
        vm.OnlyModified = true;
        Assert.Empty(vm.FilteredMods);
        vm.OpenCommandPaletteCommand.Execute(null);
        Assert.True(vm.IsCommandPaletteOpen);
        Assert.True(vm.IsAnyModalOpen);
        Assert.True(vm.Palette.HasResults);

        vm.Palette.Query = "9000003";
        var modHit = Assert.Single(vm.Palette.FilteredEntries, e => e.Kind == PaletteItemKind.Mod);
        vm.Palette.ExecuteEntryCommand.Execute(modHit);

        Assert.False(vm.IsCommandPaletteOpen);
        Assert.Equal("Mods", vm.ActiveSection);
        Assert.Equal(env.ModCKey, vm.SelectedMod?.StableKey);
        Assert.Contains(vm.SelectedMod, vm.FilteredMods);
        Assert.False(vm.OnlyModified);
        Assert.Empty(vm.SearchText);

        // 2) CloseTopModal 优先级：Confirm > Palette > CrashDialog
        vm.LatestCrashReport = CreateDummyCrashReport();
        vm.IsCrashDialogOpen = true;
        vm.Palette.Open(new[]
        {
            new PaletteEntry { Id = "p1", Kind = PaletteItemKind.Page, Title = "首页", Execute = () => { } },
        });
        var pendingConfirm = vm.Confirm.ShowAsync(new ConfirmRequest
        {
            Title = "顶层确认",
            Message = "测试 Esc 逐层关闭",
        }, TestContext.Current.CancellationToken);

        Assert.True(vm.IsAnyModalOpen);

        // 第 1 次 Esc 关闭 Confirm
        Assert.True(vm.CloseTopModal());
        Assert.Equal(ConfirmResult.Cancel, await pendingConfirm);
        Assert.False(vm.IsConfirmOpen);
        Assert.True(vm.IsCommandPaletteOpen);
        Assert.True(vm.IsCrashDialogOpen);

        // 第 2 次 Esc 关闭 Palette
        Assert.True(vm.CloseTopModal());
        Assert.False(vm.IsCommandPaletteOpen);
        Assert.True(vm.IsCrashDialogOpen);

        // 第 3 次 Esc 关闭 CrashDialog
        Assert.True(vm.CloseTopModal());
        Assert.False(vm.IsCrashDialogOpen);
        Assert.False(vm.IsAnyModalOpen);

        // 无模态时返回 false
        Assert.False(vm.CloseTopModal());

        vm.ShutdownOnExit();
    }

    // ==================== 5. UI Service Seams + B4 Background Failure Pill ====================

    [Fact]
    public async Task UiServiceSeams_route_dialogs_shell_file_pickers_and_b4_background_sync_failure()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;
        await vm.LoadAndIndexAsync(env.Installation.InstallRoot);

        // 1) DeleteProfileCommand 走 IDialogService（破坏性默认 Cancel）
        var targetProfile = Assert.Single(vm.Profiles, p => p.Id == "profile-min");
        env.Dialog.Responder = _ => ConfirmResult.Cancel;
        await vm.DeleteProfileCommand.ExecuteAsync(targetProfile);
        Assert.Single(env.Dialog.Requests);
        Assert.True(env.Dialog.Requests[0].IsDestructive);
        Assert.Equal(ConfirmDefaultFocus.Cancel, env.Dialog.Requests[0].EffectiveDefaultFocus);
        Assert.Contains(vm.Profiles, p => p.Id == "profile-min");

        env.Dialog.Responder = _ => ConfirmResult.Primary;
        await vm.DeleteProfileCommand.ExecuteAsync(targetProfile);
        Assert.DoesNotContain(vm.Profiles, p => p.Id == "profile-min");

        // 2) IShellService：OpenWorkshopPage / OpenInExplorer / CopyCrashSummary
        vm.OpenWorkshopPageCommand.Execute("9000001");
        Assert.Contains("https://steamcommunity.com/sharedfiles/filedetails/?id=9000001", env.Shell.OpenedUris);

        vm.OpenInExplorerCommand.Execute(env.ModAVpkPath);
        Assert.Contains(env.ModAVpkPath, env.Shell.RevealedPaths);

        vm.LatestCrashReport = CreateDummyCrashReport();
        vm.CopyCrashSummaryCommand.Execute(null);
        Assert.Single(env.Shell.ClipboardTexts);
        Assert.Contains("脱敏", env.Shell.ClipboardTexts[0]);
        Assert.DoesNotContain("TEST-CRASH-001", env.Shell.ClipboardTexts[0]);

        // 3) IFileDialogService：ChooseGameFolder / PickPackToImport
        env.FileDialog.NextFolder = null;
        await vm.ChooseGameFolderCommand.ExecuteAsync(null);
        Assert.Equal(1, env.FileDialog.FolderCalls);

        env.FileDialog.NextOpenFile = null;
        await vm.PickPackToImportCommand.ExecuteAsync(null);
        Assert.Equal(1, env.FileDialog.OpenFileCalls);

        // 4) B4：后台工坊同步失败显式上浮状态胶囊（不静默吞掉），恢复成功后自动清除
        env.NextWorkshopSyncResult = new WorkshopSyncResult
        {
            Requested = 3,
            UpdatedCount = 0,
            NetworkSucceeded = false,
            Error = "模拟网络超时",
            Items = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal),
        };
        await vm.SyncWorkshopMetadataCommand.ExecuteAsync(null);
        Assert.True(vm.HasBackgroundIssue);
        Assert.Equal(Tone.Danger, vm.BackgroundStatusTone);
        Assert.Contains("模拟网络超时", vm.BackgroundStatusText);

        env.NextWorkshopSyncResult = new WorkshopSyncResult
        {
            Requested = 3,
            UpdatedCount = 0,
            NetworkSucceeded = true,
            UsedEndpointHost = "api.steamchina.com",
            Items = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal),
        };
        var callsBeforeManualSync = env.WorkshopFetchCallCount;
        await vm.SyncWorkshopMetadataCommand.ExecuteAsync(null);
        Assert.False(vm.HasBackgroundIssue);
        Assert.Equal(Tone.Neutral, vm.BackgroundStatusTone);
        // 手动同步只触发一次远端拉取，不再与内部扫描后的自动静默同步并发重复请求
        Assert.Equal(callsBeforeManualSync + 1, env.WorkshopFetchCallCount);
        Assert.Contains(vm.DiagnosticLogs, l => l.Contains("api.steamchina.com", StringComparison.Ordinal));

        vm.ShutdownOnExit();
    }

    // ==================== Isolated Test Harness & Fakes ====================

    private static CrashDiagnosisReport CreateDummyCrashReport() => new()
    {
        ReportId = "TEST-CRASH-001",
        CapturedUtc = DateTimeOffset.UtcNow,
        IsAbnormalExit = true,
        ExitCode = -1073741819,
        PrimaryCauseTitle = "模拟诊断报告",
        PrimaryCauseExplanation = "仅用于测试复制剪贴板与 Esc 关闭链。",
        SuggestedAction = "无需操作",
        SuspectMods = Array.Empty<CrashSuspectMod>(),
        KeyErrorLines = new[] { "TEST ERROR LINE" },
        ConsoleLogTail = Array.Empty<string>(),
        EnabledModNames = Array.Empty<string>(),
    };

    private sealed class IsolatedTestEnv : IDisposable
    {
        public required string RootDir { get; init; }
        public required GameInstallation Installation { get; init; }
        public required MainViewModel ViewModel { get; init; }
        public required RecordingDialogService Dialog { get; init; }
        public required RecordingShellService Shell { get; init; }
        public required RecordingFileDialogService FileDialog { get; init; }
        public required RecordingActivityLog Activity { get; init; }
        public required string ModAKey { get; init; }
        public required string ModBKey { get; init; }
        public required string ModCKey { get; init; }
        public required string ModAVpkPath { get; init; }
        public required string ModBVpkPath { get; init; }
        public required string ModCVpkPath { get; init; }

        public int WorkshopFetchCallCount;
        public Func<CancellationToken, Task<WorkshopSyncResult>>? FetchOverride { get; set; }

        public WorkshopSyncResult NextWorkshopSyncResult { get; set; } = new()
        {
            Requested = 0,
            UpdatedCount = 0,
            NetworkSucceeded = true,
            Items = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal),
        };

        public static IsolatedTestEnv CreateThreeWayAk47()
        {
            var root = Path.Combine(Path.GetTempPath(), $"l4d2mods-w3-test-{Guid.NewGuid():N}");
            var dataDir = Path.Combine(root, "data");
            var installRoot = Path.Combine(root, "Left 4 Dead 2");
            var gameDataRoot = Path.Combine(installRoot, "left4dead2");
            var addonsRoot = Path.Combine(gameDataRoot, "addons");
            var workshopRoot = Path.Combine(addonsRoot, "workshop");

            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(workshopRoot);

            var modAPath = Path.Combine(workshopRoot, "9000001.vpk");
            var modBPath = Path.Combine(workshopRoot, "9000002.vpk");
            var modCPath = Path.Combine(workshopRoot, "9000003.vpk");

            // A: models + materials + sound + scripts + sound.cache
            VpkPatchWriter.WriteVpk1(modAPath, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["models/v_models/v_rifle_ak47.mdl"] = Encoding.ASCII.GetBytes("AK47_MODEL_FROM_MOD_A_PAYLOAD"),
                ["materials/models/weapons/ak47/ak47_body.vmt"] = Encoding.ASCII.GetBytes("\"VertexLitGeneric\" { \"$basetexture\" \"models/weapons/ak47/a\" }"),
                ["sound/weapons/ak47/gunfire/ak47_fire.wav"] = Encoding.ASCII.GetBytes("WAV_SOUND_FROM_MOD_A_PAYLOAD"),
                ["scripts/vscripts/ak47_recoil.nut"] = Encoding.ASCII.GetBytes("// recoil script A"),
                ["sound/sound.cache"] = Encoding.ASCII.GetBytes("CACHE_A"),
            });

            // B: sound + scripts + sound.cache
            VpkPatchWriter.WriteVpk1(modBPath, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["sound/weapons/ak47/gunfire/ak47_fire.wav"] = Encoding.ASCII.GetBytes("WAV_SOUND_FROM_MOD_B_DIFFERENT_BYTES"),
                ["scripts/vscripts/ak47_recoil.nut"] = Encoding.ASCII.GetBytes("// recoil script B different"),
                ["sound/sound.cache"] = Encoding.ASCII.GetBytes("CACHE_B"),
            });

            // C: models + materials + sound.cache
            VpkPatchWriter.WriteVpk1(modCPath, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["models/v_models/v_rifle_ak47.mdl"] = Encoding.ASCII.GetBytes("AK47_MODEL_FROM_MOD_C_DIFFERENT"),
                ["materials/models/weapons/ak47/ak47_body.vmt"] = Encoding.ASCII.GetBytes("\"VertexLitGeneric\" { \"$basetexture\" \"models/weapons/ak47/c\" }"),
                ["sound/sound.cache"] = Encoding.ASCII.GetBytes("CACHE_C"),
            });

            var installation = new GameInstallation
            {
                SteamLibraryRoot = root,
                InstallRoot = installRoot,
                GameDataRoot = gameDataRoot,
                InstallDirectoryName = "Left 4 Dead 2",
                BuildId = "W3-TEST",
                ManifestValid = true,
                IsUsable = true,
            };

            File.WriteAllText(
                installation.AddonListPath,
                "\"AddonList\"\r\n{\r\n\t\"workshop\\9000001.vpk\"\t\t\"1\"\r\n\t\"workshop\\9000002.vpk\"\t\t\"1\"\r\n\t\"workshop\\9000003.vpk\"\t\t\"1\"\r\n}\r\n",
                new UTF8Encoding(false));

            var dbPath = Path.Combine(dataDir, "index.db");
            var workspaceStore = new WorkspaceStateStore(Path.Combine(dataDir, "workspace_state.json"));
            var profileStore = new ProfileStore(Path.Combine(dataDir, "profiles.json"));
            profileStore.Upsert(new ModProfile
            {
                Id = "profile-all",
                Name = "全开方案",
                Role = "coop",
                States = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"workshop\9000001.vpk"] = true,
                    [@"workshop\9000002.vpk"] = true,
                    [@"workshop\9000003.vpk"] = true,
                },
            });
            profileStore.Upsert(new ModProfile
            {
                Id = "profile-min",
                Name = "精简方案",
                Role = "personal",
                States = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"workshop\9000001.vpk"] = true,
                    [@"workshop\9000002.vpk"] = false,
                    [@"workshop\9000003.vpk"] = false,
                },
            });

            var overrideService = new ConflictOverrideService(
                manifestPath: Path.Combine(dataDir, "override_patch_manifest.json"),
                workDirectory: Path.Combine(dataDir, "override_work"));

            var dialog = new RecordingDialogService();
            var shell = new RecordingShellService();
            var fileDialog = new RecordingFileDialogService();
            var activity = new RecordingActivityLog();

            IsolatedTestEnv? envRef = null;

            var vm = new MainViewModel(
                conflictAnalyzer: null,
                workspaceStateStore: workspaceStore,
                detectGame: _ => new GameDetectionResult
                {
                    SteamRoot = root,
                    GameRunState = GameRunState.NotRunning,
                    Account = new AccountScope { SteamId64 = "76561198000000099", Confidence = AccountConfidence.High, Evidence = "w3-test" },
                    Candidates = new[] { installation },
                    Preferred = installation,
                    Diagnostics = new[] { "w3-isolated-test" },
                },
                recoveryService: null,
                watchController: new NoOpWatchController(),
                searchDebounceDelay: TimeSpan.Zero,
                fetchWorkshopMetadata: (_, ct) =>
                {
                    Interlocked.Increment(ref envRef!.WorkshopFetchCallCount);
                    return envRef.FetchOverride?.Invoke(ct) ?? Task.FromResult(envRef.NextWorkshopSyncResult);
                },
                scanCoordinator: new IsolatedScanCoordinator(dbPath),
                profileStore: profileStore,
                diskSpaceProbe: null,
                dialogService: dialog,
                shellService: shell,
                fileDialogService: fileDialog,
                activityLog: activity,
                overrideService: overrideService,
                workDirectory: Path.Combine(root, "state"));

            envRef = new IsolatedTestEnv
            {
                RootDir = root,
                Installation = installation,
                ViewModel = vm,
                Dialog = dialog,
                Shell = shell,
                FileDialog = fileDialog,
                Activity = activity,
                ModAKey = "workshop:9000001",
                ModBKey = "workshop:9000002",
                ModCKey = "workshop:9000003",
                ModAVpkPath = modAPath,
                ModBVpkPath = modBPath,
                ModCVpkPath = modCPath,
            };

            return envRef;
        }

        public void Dispose()
        {
            if (Directory.Exists(RootDir))
            {
                try
                {
                    Directory.Delete(RootDir, recursive: true);
                }
                catch
                {
                    // SQLite 句柄释放后由系统临时目录回收
                }
            }
        }
    }

    private sealed class IsolatedScanCoordinator : ILibraryScanCoordinator
    {
        private readonly LibraryScanCoordinator _inner = new();
        private readonly string _databasePath;

        public IsolatedScanCoordinator(string databasePath) => _databasePath = databasePath;

        public Task<LibraryScanOutcome> ScanAsync(LibraryScanRequest request, CancellationToken cancellationToken = default) =>
            _inner.ScanAsync(request with { DatabasePath = _databasePath }, cancellationToken);
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public List<ConfirmRequest> Requests { get; } = new();
        public Func<ConfirmRequest, ConfirmResult> Responder { get; set; } = _ => ConfirmResult.Primary;

        public Task<ConfirmResult> ConfirmAsync(ConfirmRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Responder(request));
        }
    }

    private sealed class RecordingShellService : IShellService
    {
        public List<string> OpenedUris { get; } = new();
        public List<string> RevealedPaths { get; } = new();
        public List<string> ClipboardTexts { get; } = new();

        public void OpenUri(string uri) => OpenedUris.Add(uri);
        public void RevealInExplorer(string path) => RevealedPaths.Add(path);
        public void SetClipboardText(string text) => ClipboardTexts.Add(text);
    }

    private sealed class RecordingFileDialogService : IFileDialogService
    {
        public string? NextOpenFile { get; set; }
        public string? NextSaveFile { get; set; }
        public string? NextFolder { get; set; }
        public int OpenFileCalls { get; private set; }
        public int SaveFileCalls { get; private set; }
        public int FolderCalls { get; private set; }

        public string? PickOpenFile(string title, string filter)
        {
            OpenFileCalls++;
            return NextOpenFile;
        }

        public string? PickSaveFile(string title, string defaultFileName, string filter)
        {
            SaveFileCalls++;
            return NextSaveFile;
        }

        public string? PickFolder(string title)
        {
            FolderCalls++;
            return NextFolder;
        }
    }

    private sealed class RecordingActivityLog : IActivityLog
    {
        private readonly ObservableCollection<ActivityEntry> _items = new();

        public RecordingActivityLog()
        {
            Items = new ReadOnlyObservableCollection<ActivityEntry>(_items);
        }

        public ReadOnlyObservableCollection<ActivityEntry> Items { get; }

        public void Record(ActivityKind kind, string title, string? detail = null)
        {
            _items.Add(new ActivityEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = kind,
                Title = title,
                Detail = detail,
            });
        }

        public void Clear() => _items.Clear();
    }

    private sealed class NoOpWatchController : IAddonWatchController
    {
        public string? ActiveNormalizedInstallRoot => null;
        public bool IsWatching => false;
        public event Action<AddonWatchBatch>? BatchReady
        {
            add { }
            remove { }
        }

        public Task SwitchInstallationAsync(GameInstallation? installation, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Workshop_scans_are_local_until_enabled_and_manual_sync_still_works()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;
        try
        {
            Assert.False(vm.AutoSyncWorkshop);
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
            await vm.RefreshAllAsync();
            Assert.Equal(0, env.WorkshopFetchCallCount);
            var settings = new UiPreferencesStore(Path.Combine(env.RootDir, "state", UiPreferencesStore.FileName));
            vm.AutoSyncWorkshop = true;
            Assert.True(settings.Load().AutoSyncWorkshop);
            await vm.RefreshAllAsync();
            Assert.True(env.WorkshopFetchCallCount > 0);
            vm.AutoSyncWorkshop = false;
            Assert.False(settings.Load().AutoSyncWorkshop);
            var calls = env.WorkshopFetchCallCount;
            await vm.RefreshAllAsync();
            Assert.Equal(calls, env.WorkshopFetchCallCount);
            await vm.SyncWorkshopMetadataCommand.ExecuteAsync(null);
            Assert.True(env.WorkshopFetchCallCount > calls);
            var restarted = new MainViewModel(null, workDirectory: Path.Combine(env.RootDir, "state"));
            try { Assert.False(restarted.AutoSyncWorkshop); }
            finally { restarted.ShutdownOnExit(); }
        }
        finally { vm.ShutdownOnExit(); }
    }

    [Fact]
    public async Task Export_full_report_requires_opt_in_for_each_file_and_redacted_export_does_not()
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;
        try
        {
            vm.LatestCrashReport = CreateDummyCrashReport();
            var safe = Path.Combine(env.RootDir, "safe.zip");
            env.FileDialog.NextSaveFile = safe;
            await vm.ExportLatestCrashReportCommand.ExecuteAsync(null);
            Assert.Empty(env.Dialog.Requests);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(safe)) Assert.Equal(2, zip.Entries.Count);
            var full = Path.Combine(env.RootDir, "full.zip");
            env.FileDialog.NextSaveFile = full;
            env.Dialog.Responder = _ => ConfirmResult.Cancel;
            await vm.ExportFullCrashReportCommand.ExecuteAsync(null);
            Assert.False(File.Exists(full));
            Assert.Equal(ConfirmDefaultFocus.Cancel, Assert.Single(env.Dialog.Requests).EffectiveDefaultFocus);
            env.Dialog.Responder = _ => ConfirmResult.Primary;
            await vm.ExportFullCrashReportCommand.ExecuteAsync(null);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(full)) Assert.NotNull(zip.GetEntry("02-console-tail.log"));
            Assert.Equal(2, env.Dialog.Requests.Count);
        }
        finally { vm.ShutdownOnExit(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabling_or_exiting_cancels_running_automatic_sync(bool shutdown)
    {
        using var env = IsolatedTestEnv.CreateThreeWayAk47();
        var vm = env.ViewModel;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.FetchOverride = async token =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(20), token); }
            finally { if (token.IsCancellationRequested) stopped.TrySetResult(); }
            return env.NextWorkshopSyncResult;
        };
        try
        {
            vm.AutoSyncWorkshop = true;
            var restarted = new MainViewModel(null, workDirectory: Path.Combine(env.RootDir, "state"));
            try { Assert.True(restarted.AutoSyncWorkshop); }
            finally { restarted.ShutdownOnExit(); }
            await vm.LoadAndIndexAsync(env.Installation.InstallRoot);
            Assert.Equal(1, env.WorkshopFetchCallCount);
            if (shutdown) vm.ShutdownOnExit();
            else vm.AutoSyncWorkshop = false;
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(vm.HasBackgroundIssue);
        }
        finally { vm.ShutdownOnExit(); }
    }
}
