using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Vpk;
using Xunit;

namespace L4D2Mods.Tests;

public sealed class OverridePreviewIntegrityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("override-preview-");
    private readonly GameInstallation _game;
    private readonly ConflictOverrideService _service;
    private const string Config = "\"AddonList\"\n{\n\t\"a.vpk\" \"1\"\n\t\"b.vpk\" \"1\"\n}\n";
    private const string Mat = "materials/test.vmt";
    private const string Texture = "materials/shared.vtf";
    private const string Sound = "sound/demo.wav";
    private static readonly byte[] Material = "UnlitGeneric { $basetexture shared }"u8.ToArray();
    private string Patch => Path.Combine(_game.AddonsRoot, ConflictOverrideService.PatchFileName);

    public OverridePreviewIntegrityTests()
    {
        _game = new GameInstallation
        {
            SteamLibraryRoot = _root.FullName,
            InstallRoot = _root.FullName,
            GameDataRoot = Path.Combine(_root.FullName, "left4dead2"),
            InstallDirectoryName = "Left 4 Dead 2",
            ManifestValid = true,
            IsUsable = true,
        };
        Directory.CreateDirectory(_game.AddonsRoot);
        File.WriteAllText(_game.AddonListPath, Config);
        _service = new ConflictOverrideService(Path.Combine(_root.FullName, "manifest.json"));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string Write(string name, params (string Path, byte[] Bytes)[] resources)
    {
        var path = Path.Combine(_game.AddonsRoot, name + ".vpk");
        VpkPatchWriter.WriteVpk1(path, resources.ToDictionary(x => x.Path, x => x.Bytes));
        return path;
    }

    private OverridePreview Preview(string file, params string[] paths) =>
        _service.BuildGroupPreview(paths, Path.GetFileName(file), file, Path.GetFileName(file), ["other"]);

    private void AssertUnchanged(OverrideApplyResult result)
    {
        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal(0, result.AppliedPreviewCount);
        Assert.Equal(Config, File.ReadAllText(_game.AddonListPath));
        Assert.False(File.Exists(Patch));
        Assert.False(File.Exists(_service.ManifestPath));
        Assert.False(Directory.Exists(_service.OverrideJournalDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Changed_dependency_with_identical_size_and_timestamp_requires_new_preview(bool batch)
    {
        var src = Write("a", (Mat, Material), (Texture, [1, 2]));
        var p = Preview(src, Mat);
        Assert.Contains(Texture, p.FilesToBundle);
        var stamp = File.GetLastWriteTimeUtc(src);
        var length = new FileInfo(src).Length;
        Write("a", (Mat, Material), (Texture, [1, 3]));
        File.SetLastWriteTimeUtc(src, stamp);
        Assert.Equal(length, new FileInfo(src).Length);

        var failed = batch ? _service.ApplyOverridesBatch(_game, [p], false) : _service.ApplyOverride(_game, p, false);
        AssertUnchanged(failed);
        Assert.Contains("预览", failed.Error);
        var applied = _service.ApplyOverride(_game, Preview(src, Mat), false);
        Assert.True(applied.Success, applied.Error);
        Assert.Equal(1, applied.AppliedPreviewCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Losing_the_patch_cannot_silently_discard_active_rules(bool batch)
    {
        var file = Write("source", (Sound, [1]), (Texture, [2]));
        Assert.True(_service.ApplyOverride(_game, Preview(file, Sound), false).Success);
        File.Delete(Patch);
        var manifest = File.ReadAllBytes(_service.ManifestPath);
        var config = File.ReadAllBytes(_game.AddonListPath);
        var next = Preview(file, Texture);
        var result = batch ? _service.ApplyOverridesBatch(_game, [next], false)
            : _service.ApplyOverride(_game, next, false);
        Assert.False(result.Success);
        Assert.Equal(manifest, File.ReadAllBytes(_service.ManifestPath));
        Assert.Equal(config, File.ReadAllBytes(_game.AddonListPath));
        Assert.False(File.Exists(Patch));
    }

    [Fact]
    public void External_rule_edits_during_resource_selection_must_survive()
    {
        var file = Write("source", (Sound, [1]), (Texture, [2]));
        Assert.True(_service.ApplyOverride(_game, Preview(file, Sound), false).Success);
        var patch = File.ReadAllBytes(Patch);
        var config = File.ReadAllBytes(_game.AddonListPath);
        var edited = File.ReadAllText(_service.ManifestPath) + "  ";
        var result = _service.ApplyOverrideInternal(_game, Preview(file, Texture), false, stage =>
        {
            if (stage == CommitCheckpoint.BeforeTargetVerification)
                File.WriteAllText(_service.ManifestPath, edited);
        });
        Assert.False(result.Success);
        Assert.Equal(edited, File.ReadAllText(_service.ManifestPath));
        Assert.Equal(patch, File.ReadAllBytes(Patch));
        Assert.Equal(config, File.ReadAllBytes(_game.AddonListPath));
    }

    [Fact]
    public void Missing_resource_is_not_satisfied_by_a_duplicate_in_the_fallback_patch()
    {
        const string a = "sound/tone_a.wav", b = "sound/tone_b.wav";
        var file = Write("source", (a, [1]), (b, [2]));
        Assert.True(_service.ApplyOverride(_game, Preview(file, a, b), false).Success);
        File.Delete(file);
        // Older releases saved multiple paths in a single rule.
        var group = _service.LoadRules()[0] with { ConflictPath = a + "|" + b, BundledFiles = [a, b] };
        File.WriteAllText(_service.ManifestPath, System.Text.Json.JsonSerializer.Serialize(new[] { group }));
        var bytes = File.ReadAllBytes(Patch);
        var position = bytes.AsSpan().IndexOf("tone_b"u8);
        Assert.True(position >= 0);
        bytes[position + 5] = (byte)'a';
        File.WriteAllBytes(Patch, bytes);
        var next = Write("other", (Texture, [3]));
        var result = _service.ApplyOverride(_game, Preview(next, Texture), false);
        Assert.False(result.Success);
        Assert.Equal(bytes, File.ReadAllBytes(Patch));
    }

    [Fact]
    public void Stale_source_must_not_commit_the_rest_of_a_batch()
    {
        var first = Preview(Write("a", (Mat, Material)), Mat);
        var second = Preview(Write("b", (Sound, [1])), Sound);
        File.Delete(second.WinnerVpkPath);
        AssertUnchanged(_service.ApplyOverridesBatch(_game, [first, second], false));
    }

    [Fact]
    public void Damaged_entry_with_unchanged_directory_must_not_replace_an_existing_patch()
    {
        var previous = Preview(Write("a", (Sound, [1])), Sound);
        Assert.True(_service.ApplyOverride(_game, previous, false).Success);
        var before = new[] { Patch, _service.ManifestPath, _game.AddonListPath }.ToDictionary(s => s, File.ReadAllBytes);
        var next = Preview(Write("b", (Sound, [2])), Sound);
        var content = File.ReadAllBytes(next.WinnerVpkPath);
        content[^1] ^= 1;
        File.WriteAllBytes(next.WinnerVpkPath, content);
        Assert.False(_service.ApplyOverride(_game, next, false).Success);
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_missing_file_or_entry_must_not_offer_a_confirmation()
    {
        var src = Write("a", (Mat, Material));
        Assert.False(Preview(src, Mat, Sound).Allowed);
        File.Delete(src);
        Assert.False(Preview(src, Mat).Allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stale_allowed_flag_cannot_override_a_script(bool batch)
    {
        const string script = "scripts/vscripts/game.nut";
        var src = Write("a", (Mat, Material), (script, [1]));
        var stale = Preview(src, Mat) with { ConflictPath = script, ConflictPaths = [script] };
        AssertUnchanged(batch ? _service.ApplyOverridesBatch(_game, [stale], false)
            : _service.ApplyOverride(_game, stale, false));
    }

    [Theory]
    [InlineData("materials/../scripts/config.vtf")]
    [InlineData("sound/a.wav|scripts/foo.txt")]
    [InlineData("models/maps.bsp ")]
    public void Ambiguous_entries_are_not_patchable(string path) =>
        Assert.Equal(OverrideTier.BlockedLogic, ConflictOverrideService.ClassifyTier(path));

    [Fact]
    public void A_dependency_conflict_skips_its_whole_group_and_reports_only_new_successes()
    {
        const string other = "materials/other.vmt";
        const string clean = "sound/independent.wav";
        const string prior = "sound/old.wav";
        var a = Write("a", (Mat, Material), (Texture, [1]), (Sound, [2]), (clean, [4]), (prior, [5]));
        var b = Write("b", (other, Material), (Texture, [3]));
        Assert.True(_service.ApplyOverride(_game, Preview(a, prior), false).Success);
        var result = _service.ApplyOverridesBatch(_game,
            [Preview(a, Mat, Sound), Preview(b, other), Preview(a, clean)], false);
        Assert.True(result.Success, result.Error);
        Assert.NotEmpty(result.Warnings);
        Assert.Equal(1, result.AppliedPreviewCount);
        Assert.Equal(2, result.ActiveRuleCount);
        Assert.Equal([clean, prior], _service.LoadRules().Select(r => r.ConflictPath).Order().ToArray());
    }

    [Fact]
    public void Last_selection_wins_duplicates_without_double_counting()
    {
        var first = Preview(Write("a", (Sound, [1])), Sound);
        var second = Preview(Write("b", (Sound, [2])), Sound);
        var result = _service.ApplyOverridesBatch(_game, [first, second], false);
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.AppliedPreviewCount);
        Assert.Equal(second.WinnerStableKey, Assert.Single(_service.LoadRules()).WinnerStableKey);
    }

    [Fact]
    public void A_blocked_item_is_not_silently_ignored_by_a_batch()
    {
        const string blocked = "scripts/game.nut";
        var src = Write("a", (Sound, [1]), (blocked, [2]));
        AssertUnchanged(_service.ApplyOverridesBatch(_game, [Preview(src, Sound), Preview(src, blocked)], false));
    }

    [Fact]
    public void Unrelated_resource_changes_do_not_invalidate_a_confirmed_selection()
    {
        var src = Write("a", (Sound, [1]), (Texture, [2]));
        var preview = Preview(src, Sound);
        Write("a", (Sound, [1]), (Texture, [3, 4]));
        var result = _service.ApplyOverride(_game, preview, false);
        Assert.True(result.Success, result.Error);
        Assert.Equal([Sound], Assert.Single(_service.LoadRules()).BundledFiles);
    }

    [Fact]
    public void A_shared_texture_counts_once_across_previews_and_retained_rules()
    {
        const string second = "materials/second.vmt";
        const string third = "materials/third.vmt";
        var texture = new byte[64 * 1024];
        var file = Write("a", (Mat, Material), (second, Material), (third, Material), (Texture, texture));
        var service = new ConflictOverrideService(_service.ManifestPath)
        {
            MaxPatchBytes = texture.Length + 3L * Material.Length,
        };
        Assert.True(service.ApplyOverride(_game, Preview(file, Mat), false).Success);
        var batch = service.ApplyOverridesBatch(_game, [Preview(file, second), Preview(file, third)], false);
        Assert.True(batch.Success, batch.Error);
        Assert.Equal(2, batch.AppliedPreviewCount);
        Assert.Equal(4, batch.TotalBundledFiles);
    }

    [Fact]
    public void Separate_smaller_selections_cannot_exceed_the_total_budget_when_combined()
    {
        var file = Write("a", (Sound, new byte[1000]), (Texture, new byte[1000]));
        var service = new ConflictOverrideService(_service.ManifestPath) { MaxPatchBytes = 1500 };
        var preview = service.BuildGroupPreview([Sound, Texture], "a", file, "A", ["B"]);
        Assert.False(preview.Allowed);
        Assert.Contains("内存预算", preview.BlockReason);
        var failed = service.ApplyOverridesBatch(_game, [Preview(file, Sound), Preview(file, Texture)], false);
        AssertUnchanged(failed);
        Assert.Contains("内存预算", failed.Error);
    }

    [Fact]
    public void Missing_source_fallback_cannot_bypass_the_budget_or_damage_previous_rules()
    {
        var first = Write("a", (Texture, new byte[1000]));
        Assert.True(_service.ApplyOverride(_game, Preview(first, Texture), false).Success);
        File.Delete(first);
        var before = new[] { Patch, _service.ManifestPath, _game.AddonListPath }.ToDictionary(s => s, File.ReadAllBytes);
        var next = Preview(Write("b", (Sound, new byte[1000])), Sound);
        var service = new ConflictOverrideService(_service.ManifestPath) { MaxPatchBytes = 1500 };
        var failed = service.ApplyOverride(_game, next, false);
        Assert.False(failed.Success);
        Assert.Contains("内存预算", failed.Error);
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Oversized_material_is_blocked_during_dependency_resolution()
    {
        var src = Write("a", (Mat, new byte[4 * 1024 * 1024 + 1]));
        var preview = Preview(src, Mat);
        Assert.False(preview.Allowed);
        Assert.Contains("4 MiB", preview.BlockReason);
        AssertUnchanged(_service.ApplyOverride(_game, preview, false));
    }

    [Fact]
    public void Model_extensions_link_both_plain_and_platform_specific_vertex_files()
    {
        var src = Write("a", ("models/a.mdl", [1]), ("models/a.dx90.vtx", [2]),
            ("models/a.vtx", [3]), ("models/b.vtx", [4]));
        foreach (var target in new[] { "models/a.mdl", "models/a.dx90.vtx", "models/a.vtx" })
        {
            var preview = Preview(src, target);
            Assert.True(preview.Allowed, preview.BlockReason);
            Assert.Equal(["models/a.dx90.vtx", "models/a.mdl", "models/a.vtx"], preview.FilesToBundle);
        }
    }
}
