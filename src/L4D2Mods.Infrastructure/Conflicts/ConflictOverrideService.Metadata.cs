using System.Text;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Steam;
using ValvePak;

namespace L4D2Mods.Infrastructure.Conflicts;

public sealed record LegacyPatchInfo(string PatchDigest, string? PatchIdentity,
    string ManifestDigest, string? ManifestIdentity, int Resources, bool Verified);

public sealed record OverrideTargetState(string? Patch, string? Rules, string? Config);

public sealed partial class ConflictOverrideService
{
    public OverrideTargetState ReadOverrideTargets(GameInstallation game)
    {
        var patch = LibraryStamp.Read(Path.Combine(game.AddonsRoot, PatchFileName))?.Fingerprint;
        return new(patch, LibraryStamp.Read(ResolveReadPath(patch))?.Fingerprint,
            LibraryStamp.Read(game.AddonListPath)?.Fingerprint);
    }

    private static byte[] OverrideAddonInfo() => Encoding.UTF8.GetBytes(
        "\"AddonInfo\"\r\n{\r\n" +
        "\taddonSteamAppID\t\"550\"\r\n" +
        "\taddontitle\t\"Safehouse - Mod Overrides\"\r\n" +
        "\taddonversion\t\"1.0\"\r\n" +
        "\taddonauthor\t\"L4D2ModManager\"\r\n" +
        "\taddondescription\t\"Local resource overrides. Manage these choices in Safehouse.\"\r\n}\r\n");

    public LegacyPatchInfo? InspectLegacyPatch(GameInstallation game)
    {
        var path = Path.Combine(game.AddonsRoot, PatchFileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var package = Package.Open(path, StringComparison.OrdinalIgnoreCase);
            var entries = IndexEntries(package);
            if (entries.ContainsKey("addoninfo.txt") || entries.Count == 0) return null;
            var patch = LibraryStamp.Read(path);
            var rulesPath = ResolveReadPath(patch?.Fingerprint);
            var manifest = LibraryStamp.Read(rulesPath);
            if (patch is null) return null;
            var evidence = new LegacyPatchInfo(patch.Digest, patch.Identity, manifest?.Digest ?? "", manifest?.Identity, entries.Count, false);
            if (manifest is null || !Directory.Exists(OverrideJournalDirectory) ||
                patch.Identity is null || manifest.Identity is null) return evidence;
            var rules = LoadRules();
            if (rules.Count == 0 || rules.Any(r => r?.BundledFiles is null || r.BundledFiles.Any(string.IsNullOrWhiteSpace)))
                return evidence;
            var expected = rules.SelectMany(r => r.BundledFiles).Select(NormalizeEntryPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!expected.SetEquals(entries.Keys) || expected.Any(p => ClassifyTier(p) == OverrideTier.BlockedLogic)) return evidence;
            return evidence with { Verified = HasPatchReceipt(game, rulesPath, patch.Digest, manifest.Digest) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private bool HasPatchReceipt(GameInstallation game, string rulesPath, string patchDigest, string manifestDigest)
    {
        if (!Directory.Exists(OverrideJournalDirectory)) return false;
        var root = GameInstallation.NormalizeInstallRoot(game.InstallRoot);
        foreach (var file in Directory.EnumerateFiles(OverrideJournalDirectory, "*.json"))
        {
            var record = ReadOverrideJournal(file);
            if (record is { SchemaVersion: 1, Stage: OverridePatchStage.Completed, PatchAfter.Exists: true, ManifestAfter.Exists: true }
                && record.PatchAfter.Sha256 == patchDigest && record.ManifestAfter.Sha256 == manifestDigest
                && string.Equals(record.NormalizedInstallRoot, root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(file), record.OperationId + ".json", StringComparison.OrdinalIgnoreCase)
                && ValidateJournalPathConfinement(record, game, rulesPath) is null)
                return true;
        }
        return false;
    }

    public string PatchBackupDirectory => Path.Combine(_workDir, "override-backups");

    private string SavePatchCopy(string path, LibraryStamp expected)
    {
        Directory.CreateDirectory(PatchBackupDirectory);
        if (File.GetAttributes(PatchBackupDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("备份目录为链接，已取消写入。");
        var backup = Path.Combine(PatchBackupDirectory, expected.Digest + ".vpk.bak");
        if (!File.Exists(backup)) File.Copy(path, backup, overwrite: false);
        if (LibraryStamp.Read(backup)?.Digest != expected.Digest || LibraryStamp.Read(path) != expected)
            throw new IOException("补丁副本核对失败或源文件已变化。");
        return backup;
    }

    public OverrideApplyResult RepairLegacyPatch(GameInstallation game, LegacyPatchInfo reviewed, bool requireGameStopped = true)
    {
        if (!reviewed.Verified)
            return new() { Success = false, Error = "无法核实补丁归属，原文件已保留。" };
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
            return new() { Success = false, Error = "游戏运行中，未更改补丁。" };
        try
        {
            using var manifestLock = WriteLock.TryAcquire(_manifestPath, "override-metadata");
            if (!manifestLock.IsHeld) throw new IOException("补丁正在使用。");
            using var configLock = WriteLock.TryAcquireForTarget(AddonListApplier.ConfigLockTargetPath(_workDir), "override-addonlist", game.AddonListPath);
            if (!configLock.IsHeld) throw new IOException("配置正在使用。");
            if (InspectLegacyPatch(game) != reviewed)
                throw new IOException("补丁或规则已变化，请刷新核对。");
            var path = Path.Combine(game.AddonsRoot, PatchFileName);
            var rules = ReadRulesForUpdate(path, new LibraryStamp(reviewed.PatchDigest, reviewed.PatchIdentity).Fingerprint);
            var needed = rules.SelectMany(r => r.BundledFiles).Select(NormalizeEntryPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var payload = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (ExtractEntries(path, needed, payload, new PatchReads(MaxPatchBytes)) != reviewed.Resources ||
                payload.Count != needed.Length || payload.Count != reviewed.Resources)
                throw new IOException("实际资源与原有规则不一致。");
            SavePatchCopy(path, new(reviewed.PatchDigest, reviewed.PatchIdentity));
            var (id, journal) = CommitPatchWithLocksHeld(game, path, OverrideOperationKind.Update, rules, payload,
                requireGameStopped, faultInjector: null, keepCurrentSwitch: true, metadataRepair: reviewed);
            return new() { Success = true, PatchVpkPath = path, OperationId = id, JournalPath = journal,
                ActiveRuleCount = rules.Count, TotalBundledFiles = payload.Count };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new() { Success = false, Error = ex.Message }; }
    }
}
