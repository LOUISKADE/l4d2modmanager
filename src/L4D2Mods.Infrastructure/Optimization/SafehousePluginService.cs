using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Configuration;
using L4D2Mods.Infrastructure.Conflicts;
using L4D2Mods.Infrastructure.Indexing;
using L4D2Mods.Infrastructure.Operations;
using L4D2Mods.Infrastructure.Steam;
using L4D2Mods.Infrastructure.Vpk;
using ValvePak;

namespace L4D2Mods.Infrastructure.Optimization;

public enum CoopFastJoinState
{
    NotInstalled = 0,
    PartiallyInstalled = 1,
    Installed = 2,
    Unavailable = 3,
}

public sealed record BrokenVmtEntry
{
    public required string SourceVpkPath { get; init; }
    public required string SourceVpkName { get; init; }
    public required string EntryPath { get; init; }
    public required string Reason { get; init; }
    public required byte[] FixedBytes { get; init; }
}

public sealed record PluginOperationResult
{
    public required bool Success { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
    public int AffectedCount { get; init; }
    public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 安全屋「一键插拔」内置插件服务（零 AI、零 VAC 风险、绝不修改原工坊 VPK）：
/// 1. VMT 材质着色器无损修复 MOD（_01_l4d2mods_vmt_fix.vpk）：扫描并修正模型材质错写为 LightmappedGeneric 的坏 .vmt；
/// 2. 联机秒进防卡顿配置插件：以带标记块方式向 autoexec.cfg / listenserver.cfg 安全插拔 cl_downloadfilter none + sv_consistency 0。
/// </summary>
public sealed class SafehousePluginService
{
    public const string VmtFixPatchFileName = "_01_l4d2mods_vmt_fix.vpk";
    public const string VpkBundlePrefix = "_02_l4d2mods_bundle_";

    private const string ListenCommands = "sv_consistency 0";
    private const string AutoexecCommands = "cl_downloadfilter none\n" + ListenCommands;
    private const string CoopMarkerStart = "// >>> L4D2ModManager:CoopFastJoin START <<<";
    private const string CoopMarkerEnd = "// >>> L4D2ModManager:CoopFastJoin END <<<";

    private static readonly Regex LightmappedShaderRegex = new(
        @"^(\uFEFF?\s*""?)LightmappedGeneric(""?\b)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex ModelShaderParamRegex = new(
        @"\$(?:phong|halflambert|lightwarptexture|rimlight|model)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>仅模型着色器（VertexLitGeneric）合法、世界笔刷绝对不应使用的强模型参数。</summary>
    private static readonly Regex StrictModelOnlyParamRegex = new(
        @"\$(?:halflambert|lightwarptexture|rimlight|model)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>仅世界笔刷（LightmappedGeneric / WorldVertexTransition）合法的参数，命中则绝不改写为模型着色器。</summary>
    private static readonly Regex WorldOnlyShaderParamRegex = new(
        @"\$(?:ssbump|basetexture2|blendmodulatetexture|bumpmap2)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _workRoot;

    public SafehousePluginService(string? workRoot = null)
    {
        _workRoot = workRoot ?? L4D2Mods.Infrastructure.Persistence.AppDataPaths.RootDirectory;
    }

    public static bool IsManagedPluginFileName(string? addonListKey)
    {
        if (string.IsNullOrWhiteSpace(addonListKey)) return false;
        var name = Path.GetFileName(addonListKey.Replace('\\', '/'));
        return string.Equals(name, ConflictOverrideService.PatchFileName, StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, VmtFixPatchFileName, StringComparison.OrdinalIgnoreCase)
               || (name.StartsWith(VpkBundlePrefix, StringComparison.OrdinalIgnoreCase)
                   && name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase));
    }

    public bool IsVmtFixInstalled(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var patchPath = Path.Combine(installation.AddonsRoot, VmtFixPatchFileName);
        if (!File.Exists(patchPath)) return false;
        var doc = new AddonListReader().Read(installation.AddonListPath);
        return doc.Exists && doc.Find(VmtFixPatchFileName)?.Enabled == true;
    }

    public IReadOnlyList<BrokenVmtEntry> ScanBrokenModelVmts(IReadOnlyList<string> vpkPaths)
        => ScanBrokenModelVmts(vpkPaths, null);

    private static IReadOnlyList<BrokenVmtEntry> ScanBrokenModelVmts(
        IReadOnlyList<string> vpkPaths, VmtSources? sources)
    {
        ArgumentNullException.ThrowIfNull(vpkPaths);
        var found = new Dictionary<string, BrokenVmtEntry>(StringComparer.OrdinalIgnoreCase);
        // 记录高优先级 VPK 已声明的 VMT 路径（无论好坏），避免低优先级坏材质反盖高优先级正常材质
        var resolvedHighestPriorityPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var vpkPath in vpkPaths)
        {
            if (sources is null && (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))) continue;
            var fileName = Path.GetFileName(vpkPath);
            if (IsManagedPluginFileName(fileName)) continue;

            try
            {
                sources?.HoldEnabledPackage(vpkPath);
                using var pkg = Package.Open(vpkPath, StringComparison.OrdinalIgnoreCase);
                if (pkg.Entries is null) continue;

                // R-05：L4D2 的 LightmappedGeneric 原生支持 $phong。
                // 无论是含 .bsp 的地图包，还是不含 .bsp 的独立世界材质重贴图包，在没有模型上下文（.mdl 或 materials/models/）时，
                // 仅凭 $phong 绝不应改写为 VertexLitGeneric！
                var hasBspMaps = pkg.Entries.ContainsKey("bsp");
                var hasModelContext = pkg.Entries.ContainsKey("mdl")
                    || pkg.Entries.Values.Any(list => list.Any(e =>
                        (e.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/')
                            .StartsWith("materials/models/", StringComparison.OrdinalIgnoreCase)));

                foreach (var (_, entries) in pkg.Entries)
                {
                    foreach (var entry in entries)
                    {
                        var path = (entry.GetFullPath() ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();
                        if (!path.EndsWith(".vmt", StringComparison.Ordinal)) continue;
                        if (!resolvedHighestPriorityPaths.Add(path)) continue;
                        if (ValvePakVpkReader.CheckedEntryLength(entry) is 0 or > 65536) continue;

                        if (sources is not null && entry.ArchiveIndex != 0x7FFF && entry.Length > 0)
                            sources.HoldFile(pkg.GetChunkFilePath(entry.ArchiveIndex));
                        pkg.ReadEntry(entry, out var bytes, validateCrc: sources is not null);
                        if (bytes is null || bytes.Length == 0) continue;

                        var text = DecodeVmtText(bytes);
                        if (!LightmappedShaderRegex.IsMatch(text)) continue;

                        // 含世界笔刷专属参数（$ssbump / $basetexture2 等）的一律跳过，绝不破坏地图渲染
                        if (WorldOnlyShaderParamRegex.IsMatch(text)) continue;

                        var isModelPath = path.StartsWith("materials/models/", StringComparison.Ordinal);
                        var hasStrictModelParams = StrictModelOnlyParamRegex.IsMatch(text);
                        var hasAnyModelParams = hasStrictModelParams || ModelShaderParamRegex.IsMatch(text);

                        // 仅当位于 materials/models/，或命中强模型专属参数，或在明确含模型上下文且无 .bsp 的包中命中 $phong 才视为坏模型材质
                        var isBroken = isModelPath
                            || hasStrictModelParams
                            || (!hasBspMaps && hasModelContext && hasAnyModelParams);
                        if (!isBroken) continue;

                        var fixedText = LightmappedShaderRegex.Replace(text, "${1}VertexLitGeneric${2}", 1).TrimStart('\uFEFF');
                        found[path] = new BrokenVmtEntry
                        {
                            SourceVpkPath = vpkPath,
                            SourceVpkName = fileName,
                            EntryPath = path,
                            Reason = isModelPath ? "模型目录错用墙壁着色器" : "含模型光照参数但错用墙壁着色器",
                            FixedBytes = new UTF8Encoding(false).GetBytes(fixedText),
                        };
                    }
                }
            }
            catch when (sources is null)
            {
                // A read-only scan can skip bad packages. An installation cannot silently
                // fall through to a lower-priority material after a source read failed.
            }
        }

        return found.Values
            .OrderBy(x => x.SourceVpkName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.EntryPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Keep package directories, winning materials and any higher-priority providers
    // stable through the config and ownership commit without loading entire VPKs.
    private sealed class VmtSources(GameInstallation game, AddonListDocument config) : IDisposable
    {
        private readonly Dictionary<string, FileStream> _handles = new(StringComparer.OrdinalIgnoreCase);

        public void HoldEnabledPackage(string path)
        {
            var key = Path.GetRelativePath(game.AddonsRoot, path);
            if (config.Find(key)?.Enabled != true)
                throw new IOException($"磁盘配置未启用 {key}，请先刷新或应用草稿再生成补丁。");
            HoldFile(path);
        }

        public void HoldFile(string path)
        {
            path = Path.GetFullPath(path);
            if (_handles.ContainsKey(path)) return;
            var parent = Path.GetDirectoryName(path)!;
            if ((!parent.Equals(Path.GetFullPath(game.AddonsRoot), StringComparison.OrdinalIgnoreCase)
                && !parent.Equals(Path.GetFullPath(game.WorkshopAddonsRoot), StringComparison.OrdinalIgnoreCase))
                || !path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
                || File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint)
                || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("材质来源不属于当前游戏库或已被重定向。");
            _handles.Add(path, new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        }

        public void Dispose()
        {
            foreach (var handle in _handles.Values) handle.Dispose();
        }
    }

    private static string DecodeVmtText(byte[] bytes)
    {
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }

            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public PluginOperationResult InstallVmtFixMod(
        GameInstallation installation,
        IReadOnlyList<string> enabledVpkPaths,
        bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new PluginOperationResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再插上修复 MOD。" };
        }

        using var pluginLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "safehouse_plugin.lock"), "vmt-fix-install");
        if (!pluginLock.IsHeld)
        {
            return new PluginOperationResult { Success = false, Error = $"另一个安全屋插件写入正在进行（持有者：{pluginLock.OwnerInfo}），请稍候重试。" };
        }

        var reader = new AddonListReader();
        var config = reader.Read(installation.AddonListPath);
        if (!config.Exists || config.Problem is not null)
        {
            return new PluginOperationResult { Success = false, Error = config.Problem ?? "缺少 addonlist.txt，无法登记修复 MOD。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, VmtFixPatchFileName);
        try
        {
            using var sources = new VmtSources(installation, config);
            var orderedVpks = OrderVpksByAddonListPriority(installation, config, enabledVpkPaths);
            var broken = ScanBrokenModelVmts(orderedVpks, sources);
            if (broken.Count == 0)
                return new PluginOperationResult
                {
                    Success = false,
                    Error = "当前启用的 MOD 未扫描到错写 LightmappedGeneric 的模型材质，无需生成修复补丁。",
                };

            var prior = ReadVmtState(installation, patchPath);
            using var tx = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.VmtFix, requireGameStopped);
            var generated = tx.Stage(patchPath, temp => WriteVmtPatch(temp, broken), prior.Patch);
            if (prior.Patch is not null && prior.Record is null && prior.Patch.Digest != generated.Digest)
                throw new IOException("同名文件与当前模组生成的补丁不一致。请先备份并移走原文件。");

            var edit = new AddonListEditor().Compute(config,
                new Dictionary<string, bool> { [VmtFixPatchFileName] = true }, insertAtTop: true);
            var inserted = edit.InsertedLines.GetValueOrDefault(VmtFixPatchFileName) ?? prior.Record?.InsertedLine;
            var record = new VmtRecord(GameInstallation.NormalizeInstallRoot(installation.InstallRoot), generated, inserted);
            tx.ReplaceManifest(record, prior.Manifest, VmtJson);
            tx.Commit(edit, checkpoint: VmtCheckpoint);

            return new PluginOperationResult
            {
                Success = true,
                AffectedCount = broken.Count,
                Message = $"已安装材质修复补丁，修复 {broken.Count} 个材质。{tx.CleanupWarning}",
                Details = broken.Select(b => $"{b.SourceVpkName} → {b.EntryPath}").ToList(),
            };
        }
        catch (Exception ex)
        {
            return new PluginOperationResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    internal Action<LibraryStep>? VmtCheckpoint { get; init; }
    private static readonly JsonSerializerOptions VmtJson = new();
    private sealed record VmtRecord(string Root, LibraryStamp Patch, string? InsertedLine);

    internal string ResolveVmtManifestPath(GameInstallation installation)
    {
        var root = GameInstallation.NormalizeInstallRoot(installation.InstallRoot);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16];
        return Path.GetFullPath(Path.Combine(_workRoot, $"vmt_fix_manifest.{id}.json"));
    }

    private (LibraryStamp? Patch, LibraryStamp? Manifest, VmtRecord? Record) ReadVmtState(
        GameInstallation installation, string patchPath)
    {
        var patch = LibraryStamp.Read(patchPath);
        var path = ResolveVmtManifestPath(installation);
        var manifest = LibraryStamp.Read(path);
        if (manifest is null) return (patch, null, null);
        var bytes = File.ReadAllBytes(path);
        var record = JsonSerializer.Deserialize<VmtRecord>(bytes, VmtJson);
        if (record?.Patch is null || Convert.ToHexString(SHA256.HashData(bytes)) != manifest.Digest ||
            !string.Equals(record.Root, GameInstallation.NormalizeInstallRoot(installation.InstallRoot), StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法核对材质修复记录，已保留现有文件。");
        if (patch is not null && patch != record.Patch)
            throw new IOException("材质修复补丁在安装后已被替换或修改，已保留现有文件。请备份并移走修改后的文件，再重新安装。");
        return (patch, manifest, record);
    }

    private static void WriteVmtPatch(string staged, IReadOnlyList<BrokenVmtEntry> broken)
    {
        var vpkEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["addoninfo.txt"] = new UTF8Encoding(false).GetBytes(
                "\"AddonInfo\"\r\n" +
                "{\r\n" +
                "\taddonSteamAppID\t\t550\r\n" +
                "\taddontitle\t\t\"[安全屋插件] 3D模型材质着色器无损修复补丁\"\r\n" +
                "\taddonversion\t\t\"1.0\"\r\n" +
                "\taddonauthor\t\t\"L4D2ModManager\"\r\n" +
                $"\taddondescription\t\"自动无损修正 {broken.Count} 个错写为 LightmappedGeneric 的模型材质，消除刷屏报错与不渲染问题，可随时一键拔除。\"\r\n" +
                "}\r\n"),
        };

        foreach (var item in broken)
        {
            vpkEntries[item.EntryPath] = item.FixedBytes;
        }

        VpkPatchWriter.WriteVpk1(staged, vpkEntries);
        using (var file = new FileStream(staged, FileMode.Open, FileAccess.Write, FileShare.None))
            file.Flush(flushToDisk: true);
        var verify = new ValvePakVpkReader().Read(staged);
        if (!verify.Succeeded || verify.EntryCount != vpkEntries.Count)
            throw new IOException($"修复 MOD 校验失败：{verify.Error}");
    }

    // 旧版本没有归属记录。只有按当前启用顺序重新生成的内容与旧补丁完全一致时才允许移除。
    private bool MatchesLegacyVmt(GameInstallation installation, AddonListDocument config, string path, LibraryStamp patch)
    {
        if (config.Find(VmtFixPatchFileName) is null) return false;
        var files = new[] { installation.AddonsRoot, installation.WorkshopAddonsRoot }
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.vpk", SearchOption.TopDirectoryOnly))
            .Where(p => config.Find(Path.GetRelativePath(installation.AddonsRoot, p))?.Enabled == true)
            .ToArray();
        var broken = ScanBrokenModelVmts(OrderVpksByAddonListPriority(installation, config, files));
        if (broken.Count == 0) return false;
        using var check = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.VmtFix, false);
        return check.Stage(path, temp => WriteVmtPatch(temp, broken), patch).Digest == patch.Digest;
    }

    private static IReadOnlyList<string> OrderVpksByAddonListPriority(
        GameInstallation installation,
        AddonListDocument config,
        IReadOnlyList<string> vpkPaths)
    {
        var rankByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Entries.Count; i++)
        {
            rankByKey.TryAdd(config.Entries[i].NormalizedKey, i);
        }

        return vpkPaths
            .Select((path, idx) =>
            {
                int rank = int.MaxValue;
                try
                {
                    var rel = Path.GetRelativePath(installation.AddonsRoot, path);
                    var norm = AddonListDocument.Normalize(rel);
                    if (rankByKey.TryGetValue(norm, out var foundRank))
                    {
                        rank = foundRank;
                    }
                }
                catch { }

                return (Path: path, Rank: rank, OriginalIndex: idx);
            })
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.OriginalIndex)
            .Select(x => x.Path)
            .ToList();
    }

    public PluginOperationResult RemoveVmtFixMod(GameInstallation installation, bool requireGameStopped = true)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
        {
            return new PluginOperationResult { Success = false, Error = "L4D2 正在运行，请先退出游戏后再拔除修复 MOD。" };
        }

        using var pluginLock = WriteLock.TryAcquire(Path.Combine(_workRoot, "safehouse_plugin.lock"), "vmt-fix-remove");
        if (!pluginLock.IsHeld)
        {
            return new PluginOperationResult { Success = false, Error = $"另一个安全屋插件写入正在进行（持有者：{pluginLock.OwnerInfo}），请稍候重试。" };
        }

        var patchPath = Path.Combine(installation.AddonsRoot, VmtFixPatchFileName);
        try
        {
            var config = new AddonListReader().Read(installation.AddonListPath);
            if (!config.Exists || config.Problem is not null)
                throw new IOException(config.Problem ?? "找不到 addonlist.txt，已保留材质补丁。");

            var prior = ReadVmtState(installation, patchPath);
            using var tx = new LibraryFileTransaction(installation, _workRoot, LibraryOperation.VmtFix, requireGameStopped);
            if (prior.Patch is { } patch)
            {
                if (prior.Record is null && !MatchesLegacyVmt(installation, config, patchPath, patch))
                    throw new IOException("无法确认同名文件是本工具生成的材质补丁。请先备份并移走该文件。");
                tx.Remove(patchPath, patch);
            }
            if (prior.Manifest is not null) tx.Remove(ResolveVmtManifestPath(installation), prior.Manifest);
            var desired = new Dictionary<string, bool>();
            if (config.Find(VmtFixPatchFileName) is not null) desired[VmtFixPatchFileName] = false;
            var inserted = new Dictionary<string, string>();
            if (prior.Record?.InsertedLine is { } line) inserted[VmtFixPatchFileName] = line;
            tx.Commit(new AddonListEditor().ComputeManagedRestore(config, desired, inserted), checkpoint: VmtCheckpoint);

            return new PluginOperationResult
            {
                Success = true,
                Message = $"已移除材质修复补丁。{tx.CleanupWarning}",
            };
        }
        catch (Exception ex)
        {
            return new PluginOperationResult { Success = false, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    public CoopFastJoinState GetCoopFastJoinState(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var autoexec = Path.Combine(installation.GameDataRoot, "cfg", "autoexec.cfg");
        var listen = Path.Combine(installation.GameDataRoot, "cfg", "listenserver.cfg");
        try
        {
            var hasAuto = HasMarkerBlock(autoexec, AutoexecCommands);
            var hasListen = HasMarkerBlock(listen, ListenCommands);
            if (hasAuto && hasListen) return CoopFastJoinState.Installed;
            if (hasAuto || hasListen) return CoopFastJoinState.PartiallyInstalled;
            return CoopFastJoinState.NotInstalled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
        {
            return CoopFastJoinState.Unavailable;
        }
    }

    public bool IsCoopFastJoinInstalled(GameInstallation installation) =>
        GetCoopFastJoinState(installation) == CoopFastJoinState.Installed;

    public PluginOperationResult InstallCoopFastJoin(GameInstallation installation, bool requireGameStopped = true) =>
        ChangeCoopFastJoin(installation, requireGameStopped, install: true);

    public PluginOperationResult RemoveCoopFastJoin(GameInstallation installation, bool requireGameStopped = true) =>
        ChangeCoopFastJoin(installation, requireGameStopped, install: false);

    private PluginOperationResult ChangeCoopFastJoin(GameInstallation installation, bool requireGameStopped, bool install)
    {
        ArgumentNullException.ThrowIfNull(installation);
        if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
            return new PluginOperationResult { Success = false, Error = "请先退出游戏后再修改联机配置插件。" };

        var cfgDir = Path.Combine(installation.GameDataRoot, "cfg");
        using var gate = WriteLock.TryAcquireForTarget(Path.Combine(_workRoot, "safehouse_coop_cfg.lock"),
            install ? "coop-fast-join-install" : "coop-fast-join-remove", cfgDir);
        if (!gate.IsHeld)
            return new PluginOperationResult { Success = false, Error = $"另一个 cfg 配置写入正在进行（{gate.OwnerInfo}），请稍后重试。" };

        var autoexec = Path.Combine(cfgDir, "autoexec.cfg");
        var listen = Path.Combine(cfgDir, "listenserver.cfg");
        return install
            ? ApplyTwoCfgFilesAtomically(installation, cfgDir, requireGameStopped,
                (autoexec, raw => ComputeUpsertedCfgBytes(raw, AutoexecCommands)),
                (listen, raw => ComputeUpsertedCfgBytes(raw, ListenCommands)),
                "已插上联机秒进防卡顿插件（autoexec.cfg 写入 cl_downloadfilter none + sv_consistency 0，listenserver.cfg 写入 sv_consistency 0）。")
            : ApplyTwoCfgFilesAtomically(installation, cfgDir, requireGameStopped,
                (autoexec, raw => ComputeRemovedCfgBytes(raw, AutoexecCommands)),
                (listen, raw => ComputeRemovedCfgBytes(raw, ListenCommands)),
                "已一键拔除联机秒进防卡顿配置块，你的原有 cfg 编码、换行与内容完整保留。");
    }

    private static void RequireLocalCfg(string path)
    {
        static bool Redirected(string file)
        {
            try { return File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        var dir = Path.GetDirectoryName(path)!;
        if (Redirected(Path.GetDirectoryName(dir)!) || Redirected(dir) || Redirected(path))
            throw new IOException($"联机配置路径已重定向，请先核对游戏目录和 {Path.GetFileName(path)}。");
    }

    private sealed record CfgFileSnapshot(string Path, bool Existed, byte[]? OriginalBytes, string? OriginalSha256);

    private static PluginOperationResult ApplyTwoCfgFilesAtomically(
        GameInstallation installation,
        string cfgDir, bool requireGameStopped,
        (string Path, Func<byte[]?, byte[]?> Transform) file1,
        (string Path, Func<byte[]?, byte[]?> Transform) file2,
        string successMessage)
    {

        CfgFileSnapshot snap1, snap2;
        byte[]? target1, target2;
        try
        {
            RequireLocalCfg(file1.Path);
            RequireLocalCfg(file2.Path);
            Directory.CreateDirectory(cfgDir);
            snap1 = CaptureCfgSnapshot(file1.Path);
            snap2 = CaptureCfgSnapshot(file2.Path);
            target1 = file1.Transform(snap1.OriginalBytes);
            target2 = file2.Transform(snap2.OriginalBytes);
        }
        catch (Exception ex)
        {
            return new PluginOperationResult
            {
                Success = false,
                Error = $"读取原有配置失败（未改动任何文件）：{ex.GetType().Name}: {ex.Message}",
            };
        }

        string? staged1 = null;
        string? staged2 = null;
        void CheckCommit()
        {
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                throw new IOException("无法确认游戏退出，暂停写入游戏配置。");
            installation.VerifySessionForWrite();
        }

        bool committed1 = false;
        string? written1Sha = null;

        try
        {
            // 先把两份目标内容暂存并校验，确保磁盘可写且字节完整
            if (target1 is not null)
            {
                staged1 = StageAndVerify(file1.Path, target1);
            }
            if (target2 is not null)
            {
                staged2 = StageAndVerify(file2.Path, target2);
            }

            // 提交文件 1
            if (staged1 is not null)
            {
                CommitStagedFile(staged1, snap1, CheckCommit);
                staged1 = null;
                committed1 = true;
                written1Sha = Sha256Hex(target1!);
            }

            // 提交文件 2
            if (staged2 is not null)
            {
                CommitStagedFile(staged2, snap2, CheckCommit);
                staged2 = null;
            }

            return new PluginOperationResult
            {
                Success = true,
                AffectedCount = 2,
                Message = successMessage,
            };
        }
        catch (Exception ex)
        {
            var rollbackNote = string.Empty;
            if (committed1)
            {
                rollbackNote = RollbackCfgFile(snap1, written1Sha, requireGameStopped);
            }

            var err = string.IsNullOrEmpty(rollbackNote)
                ? $"两文件原子写入失败（已回滚全部变更）：{ex.GetType().Name}: {ex.Message}"
                : $"写入失败（{ex.GetType().Name}: {ex.Message}）；{rollbackNote}";

            return new PluginOperationResult { Success = false, Error = err };
        }
        finally
        {
            DeleteCfgTemp(staged1);
            DeleteCfgTemp(staged2);
        }
    }

    private static void DeleteCfgTemp(string? path)
    {
        if (path is null) return;
        try
        {
            RequireLocalCfg(path);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static CfgFileSnapshot CaptureCfgSnapshot(string path)
    {
        if (!File.Exists(path))
        {
            return new CfgFileSnapshot(path, false, null, null);
        }

        var bytes = File.ReadAllBytes(path);
        return new CfgFileSnapshot(path, true, bytes, Sha256Hex(bytes));
    }

    private static string StageAndVerify(string targetPath, byte[] bytes)
    {
        var staged = targetPath + $".l4d2mods-{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!File.ReadAllBytes(staged).AsSpan().SequenceEqual(bytes))
                throw new IOException($"暂存文件校验不一致：{Path.GetFileName(targetPath)}");
            return staged;
        }
        catch
        {
            if (created) DeleteCfgTemp(staged);
            throw;
        }
    }

    private static void CommitStagedFile(string stagedPath, CfgFileSnapshot original, Action checkCommit)
    {
        checkCommit();
        RequireLocalCfg(original.Path);
        RequireLocalCfg(stagedPath);
        if (original.Existed)
        {
            using var probe = new FileStream(original.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var current = Convert.ToHexString(SHA256.HashData(probe));
            if (!string.Equals(current, original.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"文件已被其他程序修改：{Path.GetFileName(original.Path)}");
        }
        File.Move(stagedPath, original.Path, overwrite: original.Existed);
    }

    private static string RollbackCfgFile(CfgFileSnapshot snap, string? writtenSha, bool requireGameStopped)
    {
        var name = Path.GetFileName(snap.Path);
        try
        {
            if (requireGameStopped && !SteamLocator.IsGameConfirmedStopped())
                return $"未确认游戏退出，已停止回滚 {name}，请核对文件。";
            RequireLocalCfg(snap.Path);
            if (File.Exists(snap.Path) && writtenSha is not null)
            {
                var currentSha = Sha256Hex(File.ReadAllBytes(snap.Path));
                if (!string.Equals(currentSha, writtenSha, StringComparison.OrdinalIgnoreCase))
                {
                    return $"检测到 {name} 在写入后被外部并发修改，未覆盖该文件。{WriteRecoveryBackup(snap)}";
                }
            }

            if (!snap.Existed)
            {
                if (File.Exists(snap.Path)) File.Delete(snap.Path);
                return string.Empty;
            }

            var tmp = StageAndVerify(snap.Path, snap.OriginalBytes!);
            try { File.Move(tmp, snap.Path, overwrite: true); }
            finally { DeleteCfgTemp(tmp); }
            return string.Empty;
        }
        catch (Exception rbEx)
        {
            return $"回滚 {name} 失败（{rbEx.Message}），{name} 仍有变更。{WriteRecoveryBackup(snap)}";
        }
    }

    private static string WriteRecoveryBackup(CfgFileSnapshot snap)
    {
        var backupPath = snap.Path + $".l4d2mods-recovery-{Guid.NewGuid():N}.bak";
        try
        {
            RequireLocalCfg(backupPath);
            using var output = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(snap.OriginalBytes ?? "// Original file did not exist before L4D2ModManager operation.\r\n"u8.ToArray());
            return $"原始恢复副本已保存至 {backupPath}。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"无法保存恢复副本，请核对原件。{ex.Message}";
        }
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool HasMarkerBlock(string path, string commands)
    {
        RequireLocalCfg(path);
        if (!File.Exists(path)) return false;
        var (text, _) = DecodePreservingBom(File.ReadAllBytes(path));
        return StripMarkerBlock(text, commands) != text;
    }

    private const string InsertedNewline = " [added-newline]";

    private static byte[] ComputeUpsertedCfgBytes(byte[]? raw, string commands)
    {
        var (existing, encoding) = DecodePreservingBom(raw);
        var cleaned = StripMarkerBlock(existing, commands);
        var nl = cleaned.Contains("\r\n", StringComparison.Ordinal) || cleaned.Length == 0 ? "\r\n" : "\n";
        var needsSeparator = cleaned.Length > 0 && !cleaned.EndsWith('\n');
        var start = CoopMarkerStart + (needsSeparator ? InsertedNewline : "");
        var block = start + nl + commands.Replace("\n", nl, StringComparison.Ordinal) + nl + CoopMarkerEnd;
        return EncodePreservingBom(cleaned + (needsSeparator ? nl : "") + block + nl, encoding);
    }

    private static byte[]? ComputeRemovedCfgBytes(byte[]? raw, string commands)
    {
        if (raw is null) return null;
        var (existing, encoding) = DecodePreservingBom(raw);
        var cleaned = StripMarkerBlock(existing, commands);
        return existing == cleaned ? null : EncodePreservingBom(cleaned, encoding);
    }

    private static (string Text, Encoding Encoding) DecodePreservingBom(byte[]? raw)
    {
        if (raw is null || raw.Length == 0) return (string.Empty, new UTF8Encoding(false));
        var bytes = raw.AsSpan();
        if (bytes.StartsWith(Encoding.UTF32.Preamble) || bytes.StartsWith(new UTF32Encoding(true, true).Preamble))
            throw new InvalidDataException("CFG 为 UTF-32，未自动修改。");

        Encoding encoding = bytes.StartsWith(Encoding.UTF8.Preamble) ? new UTF8Encoding(true, true)
            : bytes.StartsWith(Encoding.Unicode.Preamble) ? new UnicodeEncoding(false, true, true)
            : bytes.StartsWith(Encoding.BigEndianUnicode.Preamble) ? new UnicodeEncoding(true, true, true)
            // 标记和新增命令均为 ASCII。无 BOM 时使用单字节映射，原样保留 UTF-8、GBK 等字节。
            : Encoding.Latin1;
        var text = encoding.GetString(bytes[encoding.Preamble.Length..]);
        if (text.Contains('\0', StringComparison.Ordinal)) throw new InvalidDataException("CFG 含空字符，无法确认编码。");
        return (text, encoding);
    }

    private static byte[] EncodePreservingBom(string text, Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        if (preamble.Length == 0) return body;
        var combined = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, combined, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, combined, preamble.Length, body.Length);
        return combined;
    }

    private static string StripMarkerBlock(string text, string commands)
    {
        var start = text.IndexOf(CoopMarkerStart, StringComparison.Ordinal);
        var end = text.IndexOf(CoopMarkerEnd, StringComparison.Ordinal);
        if (start < 0 && end < 0) return text;
        if (start < 0 || end <= start || (start > 0 && text[start - 1] != '\n')
            || text.LastIndexOf(CoopMarkerStart, StringComparison.Ordinal) != start
            || text.LastIndexOf(CoopMarkerEnd, StringComparison.Ordinal) != end)
            throw new InvalidDataException("联机配置标记不完整或重复，请先检查 CFG。");

        var block = text[start..end].Replace("\r\n", "\n", StringComparison.Ordinal);
        var added = block.StartsWith(CoopMarkerStart + InsertedNewline + "\n", StringComparison.Ordinal);
        var marker = CoopMarkerStart + (added ? InsertedNewline : "");
        if (block != marker + "\n" + commands + "\n")
            throw new InvalidDataException("联机配置块已由外部编辑，已保留原文。");

        end += CoopMarkerEnd.Length;
        if (end < text.Length && text[end] == '\r') end++;
        if (end < text.Length && text[end] != '\n')
            throw new InvalidDataException("联机配置结束标记异常，已保留原文。");
        if (end < text.Length) end++;
        if (added && start > 0 && (end == text.Length || text.AsSpan(end).Trim().IsEmpty))
        {
            start--;
            if (start > 0 && text[start - 1] == '\r') start--;
        }
        return text[..start] + text[end..];
    }
}
