using System.IO;
using L4D2Mods.Infrastructure.Profiles;

namespace L4D2Mods.Desktop.Coordinators;

public sealed record ProfileLoadOutcome
{
    public required IReadOnlyList<ModProfile> Profiles { get; init; }
    public bool IsRecovered { get; init; }
    public bool IsAllCorrupted { get; init; }
    public string? WarningMessage { get; init; }
    public string? DiagnosticLine { get; init; }
}

public sealed record ProfileMutationOutcome
{
    public required bool Succeeded { get; init; }
    public ModProfile? SavedProfile { get; init; }
    public bool Removed { get; init; }
    public bool IsCorruptionProtected { get; init; }
    public string? ErrorMessage { get; init; }
    public string? DiagnosticLine { get; init; }
}

/// <summary>
/// Batch D3 配装方案安全读写协调器（零 WPF 依赖，可直接单测）。
/// 包装 <see cref="ProfileStore"/> 的加载、保存与删除操作：
/// - 主文件及全部备份均损坏时，捕获 <see cref="ProfileStore"/> 抛出的保护性拒绝异常，
///   优雅提示用户已保护原数据未覆盖，绝不崩溃桌面进程或静默清空方案编辑表单。
/// </summary>
public sealed class ProfilePersistenceCoordinator
{
    private readonly ProfileStore _profileStore;

    public ProfilePersistenceCoordinator(ProfileStore? profileStore = null)
    {
        _profileStore = profileStore ?? new ProfileStore();
    }

    public ProfileLoadOutcome LoadAll()
    {
        try
        {
            var loaded = _profileStore.LoadAllWithStatus();
            var list = loaded.Value ?? Array.Empty<ModProfile>();

            if (loaded.IsAllCorrupted)
            {
                var err = string.IsNullOrWhiteSpace(loaded.ErrorMessage) ? "JSON 解析失败" : loaded.ErrorMessage;
                return new ProfileLoadOutcome
                {
                    Profiles = Array.Empty<ModProfile>(),
                    IsAllCorrupted = true,
                    WarningMessage = $"方案文件及所有备份均已损坏（{err}），已保留原文件未覆盖；修复或备份移走原文件前无法保存/删除方案。",
                    DiagnosticLine = $"[profiles] 主文件与所有备份均损坏（{err}），已进入保护性只读状态。",
                };
            }

            if (loaded.IsRecovered)
            {
                var srcName = Path.GetFileName(loaded.SourcePath ?? "备份");
                return new ProfileLoadOutcome
                {
                    Profiles = list,
                    IsRecovered = true,
                    WarningMessage = $"方案主文件异常，已自动从备份「{srcName}」恢复 {list.Count} 个方案。",
                    DiagnosticLine = $"[profiles] 主文件异常，已从备份 {srcName} 恢复 {list.Count} 项方案。",
                };
            }

            return new ProfileLoadOutcome
            {
                Profiles = list,
            };
        }
        catch (Exception ex)
        {
            return new ProfileLoadOutcome
            {
                Profiles = Array.Empty<ModProfile>(),
                WarningMessage = $"读取方案列表异常：{ex.Message}",
                DiagnosticLine = $"[profiles] 读取方案异常：{ex.GetType().Name}",
            };
        }
    }

    public ProfileMutationOutcome TryUpsert(ModProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        try
        {
            var saved = _profileStore.Upsert(profile);
            return new ProfileMutationOutcome
            {
                Succeeded = true,
                SavedProfile = saved,
            };
        }
        catch (Exception ex)
        {
            return BuildFailure("保存方案", ex);
        }
    }

    public ProfileMutationOutcome TryDelete(string profileId)
    {
        try
        {
            var removed = _profileStore.Delete(profileId);
            return new ProfileMutationOutcome
            {
                Succeeded = true,
                Removed = removed,
            };
        }
        catch (Exception ex)
        {
            return BuildFailure("删除方案", ex);
        }
    }

    private static ProfileMutationOutcome BuildFailure(string actionLabel, Exception ex)
    {
        var isCorruptionProtected = ex.Message.Contains("已拒绝覆盖", StringComparison.Ordinal)
                                    || ex.Message.Contains("均已损坏", StringComparison.Ordinal);

        var msg = isCorruptionProtected
            ? $"{actionLabel}已中止：{ex.Message}（已保留当前界面状态与磁盘原文件）"
            : $"{actionLabel}失败：{ex.Message}";

        return new ProfileMutationOutcome
        {
            Succeeded = false,
            IsCorruptionProtected = isCorruptionProtected,
            ErrorMessage = msg,
            DiagnosticLine = isCorruptionProtected
                ? $"[profiles] {actionLabel}被损坏保护拦截（未覆盖原文件）。"
                : $"[profiles] {actionLabel}失败：{ex.GetType().Name}",
        };
    }
}
