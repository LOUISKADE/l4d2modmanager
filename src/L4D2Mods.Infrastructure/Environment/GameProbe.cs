using System.Runtime.Versioning;
using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Steam;

namespace L4D2Mods.Infrastructure.Environment;

/// <summary>
/// F01：游戏与账号环境探测。只读；不启动 Steam，不读登录凭证。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GameProbe
{
    public const string GameProcessName = "left4dead2";
    public const string GameExecutable = "left4dead2.exe";
    public const int AppId = 550;

    private readonly SteamLocator _locator;

    public GameProbe(SteamLocator? locator = null)
    {
        _locator = locator ?? new SteamLocator();
    }

    /// <summary>
    /// 探测全部候选安装。可传入手工路径（优先于自动发现不覆盖，而是并列为候选）。
    /// </summary>
    public GameDetectionResult Detect(string? manualGameRoot = null, CancellationToken cancellationToken = default) =>
        Detect(manualGameRoot, probeWriteCapability: true, cancellationToken);

    /// <summary>
    /// 探测全部候选安装。可传入手工路径（优先于自动发现不覆盖，而是并列为候选）。
    /// 当 <paramref name="probeWriteCapability"/> 为 false 时严格只读，不在 addons 目录创建探针文件。
    /// </summary>
    public GameDetectionResult Detect(string? manualGameRoot, bool probeWriteCapability, CancellationToken cancellationToken = default) =>
        Detect(manualGameRoot, probeWriteCapability, cancellationToken, _locator.FindSteamRoot(),
            SteamSessionAccount.Read, () => GameProcessDetector.Probe(GameProcessName).RunState);

    internal GameDetectionResult Detect(string? manualGameRoot, bool probeWriteCapability, CancellationToken cancellationToken,
        string? steamRoot, Func<string?, AccountScope> readSession, Func<GameRunState> probeGame)
    {
        var diagnostics = new List<string>();
        var candidates = new List<GameInstallation>();

        var explicitTarget = manualGameRoot is not null;

        if (steamRoot is not null)
        {
            foreach (var library in _locator.FindLibraries(steamRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifest = _locator.ReadManifest(library);
                if (manifest is null)
                {
                    continue;
                }

                candidates.Add(BuildInstallation(library, manifest, probeWriteCapability && !explicitTarget, diagnostics));
            }
        }
        else
        {
            diagnostics.Add("自动发现不可用：没有 Steam 根目录，后续只能依赖手工路径。");
        }

        diagnostics.AddRange(_locator.Diagnostics);

        // 手工路径：可能是安装根，也可能是 left4dead2 数据目录
        GameInstallation? manualInstallation = null;
        if (!string.IsNullOrWhiteSpace(manualGameRoot))
        {
            manualInstallation = ResolveManualRoot(manualGameRoot, probeWriteCapability, out var manualProblem);
            if (manualInstallation is null)
            {
                diagnostics.Add($"手工路径无效: {manualProblem}");
            }
            else if (!candidates.Any(c => c.NormalizedKey == manualInstallation.NormalizedKey))
            {
                candidates.Add(manualInstallation);
                diagnostics.Add($"手工路径已加入候选: {manualInstallation.InstallRoot}");
            }
            else
            {
                // 与自动发现重合：沿用自动发现那份（带 manifest 与 build 信息）
                var index = candidates.FindIndex(c => c.NormalizedKey == manualInstallation.NormalizedKey);
                var found = candidates[index];
                manualInstallation = candidates[index] = new GameInstallation
                {
                    SteamLibraryRoot = found.SteamLibraryRoot, InstallRoot = found.InstallRoot,
                    GameDataRoot = found.GameDataRoot, InstallDirectoryName = found.InstallDirectoryName,
                    BuildId = found.BuildId, LastOwner = found.LastOwner, ManifestValid = found.ManifestValid,
                    WriteCapability = manualInstallation.WriteCapability, WriteProblem = manualInstallation.WriteProblem,
                    IsUsable = found.IsUsable,
                };
            }
        }

        // 显式路径无效时停止，绝不能把用户针对该目录的操作转交给另一份真实安装。
        var preferred = explicitTarget
            ? (manualInstallation is { IsUsable: true } ? manualInstallation : null)
            : candidates.Where(c => c.IsUsable && c.ManifestValid).FirstOrDefault();

        if (candidates.Count > 1)
        {
            diagnostics.Add($"发现 {candidates.Count} 个候选安装，需要用户确认使用哪一个。");
        }

        var runState = probeGame();

        var account = ResolveAccount(steamRoot, preferred?.LastOwner, diagnostics, readSession);

        return new GameDetectionResult
        {
            Candidates = candidates,
            Preferred = preferred,
            SteamRoot = steamRoot,
            GameRunState = runState,
            Account = account,
            Diagnostics = diagnostics,
        };
    }

    private static GameInstallation BuildInstallation(
        string libraryRoot,
        AppManifest manifest,
        bool probeWriteCapability,
        List<string> diagnostics)
    {
        var installRoot = Path.Combine(libraryRoot, "steamapps", "common", manifest.InstallDir);
        var gameDataRoot = Path.Combine(installRoot, "left4dead2");
        var exists = Directory.Exists(gameDataRoot);

        if (!exists)
        {
            diagnostics.Add($"清单声明 installdir=\"{manifest.InstallDir}\"，但 {gameDataRoot} 不存在。");
        }

        var (capability, problem) = probeWriteCapability
            ? ProbeWriteCapability(Path.Combine(gameDataRoot, "addons"))
            : (WriteCapability.Unknown, (string?)null);

        return new GameInstallation
        {
            SteamLibraryRoot = libraryRoot,
            InstallRoot = installRoot,
            GameDataRoot = gameDataRoot,
            InstallDirectoryName = manifest.InstallDir,
            BuildId = manifest.BuildId,
            ManifestValid = true, // SteamLocator 已验证应用编号与安装目录名。
            LastOwner = manifest.LastOwner,
            WriteCapability = capability,
            WriteProblem = problem,
            IsUsable = exists,
        };
    }

    internal static GameInstallation? ResolveManualRoot(string path, bool probeWriteCapability, out string problem)
    {
        problem = string.Empty;
        string installRoot;
        string gameDataRoot;

        string trimmed;
        try { trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = ex.Message;
            return null;
        }

        if (Directory.Exists(Path.Combine(trimmed, "addons"))
            && Path.GetFileName(trimmed).Equals("left4dead2", StringComparison.OrdinalIgnoreCase))
        {
            gameDataRoot = trimmed;
            installRoot = Path.GetDirectoryName(trimmed) ?? trimmed;
        }
        else if (File.Exists(Path.Combine(trimmed, GameExecutable)))
        {
            installRoot = trimmed;
            gameDataRoot = Path.Combine(trimmed, "left4dead2");
        }
        else if (Directory.Exists(Path.Combine(trimmed, "left4dead2", "addons"))
                 || File.Exists(Path.Combine(trimmed, "left4dead2", GameExecutable)))
        {
            installRoot = trimmed;
            gameDataRoot = Path.Combine(trimmed, "left4dead2");
        }
        else
        {
            problem = "该路径下既没有 left4dead2.exe，也没有 left4dead2\\addons。";
            return null;
        }

        var (capability, writeProblem) = probeWriteCapability
            ? ProbeWriteCapability(Path.Combine(gameDataRoot, "addons"))
            : (WriteCapability.Unknown, (string?)null);

        return new GameInstallation
        {
            SteamLibraryRoot = string.Empty,
            InstallRoot = installRoot,
            GameDataRoot = gameDataRoot,
            InstallDirectoryName = Path.GetFileName(installRoot),
            BuildId = null,
            ManifestValid = false,
            WriteCapability = capability,
            WriteProblem = writeProblem,
            IsUsable = Directory.Exists(gameDataRoot),
        };
    }

    /// <summary>
    /// 实测写能力：在 addons 目录下创建并删除一个零字节探针文件。
    /// 只读原型阶段本方法仅在 doctor 里调用，扫描路径不调用。
    /// </summary>
    public static (WriteCapability Capability, string? Problem) ProbeWriteCapability(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return (WriteCapability.Unknown, $"目录不存在: {directory}");
        }

        var probe = Path.Combine(directory, $".l4d2mods-writecheck-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0x00);
            }

            return (WriteCapability.Writable, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            return (WriteCapability.ReadOnly, $"{directory}: 拒绝访问 ({ex.Message})");
        }
        catch (IOException ex)
        {
            return (WriteCapability.ReadOnly, $"{directory}: IO 错误 ({ex.Message})");
        }
        catch (Exception ex)
        {
            return (WriteCapability.Unknown, $"{directory}: {ex.GetType().Name} ({ex.Message})");
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch
            {
                // 清理失败不影响判定
            }
        }
    }

    internal static AccountScope ResolveAccount(string? steamRoot, string? lastOwner, List<string> diagnostics,
        Func<string?, AccountScope> readSession)
    {
        // LastOwner and login history can belong to the previous user for this installation.
        // Missing subscription caches are also normal immediately after a first sign-in.
        var current = readSession(steamRoot);
        if (!current.IsActiveSession)
        {
            diagnostics.Add("未能核对 Steam 活动账号。仍可查看本地文件，不采用历史账号的订阅记录。");
            return current.SteamId64 is null ? current : AccountScope.Unknown("steam-session-unverified");
        }

        diagnostics.Add(!string.IsNullOrEmpty(lastOwner) && lastOwner != current.SteamId64
            ? "当前 Steam 客户端账号与游戏上次使用者不同，按当前客户端账号读取本地订阅。"
            : "已核对 Steam 客户端进程和本地活动账号，云端操作会另行确认登录状态。");
        return current;
    }

    public static string MaskSteamId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "(none)";
        if (id.Length <= 8) return "***";
        return $"{id[..4]}***{id[^4..]}";
    }
}
