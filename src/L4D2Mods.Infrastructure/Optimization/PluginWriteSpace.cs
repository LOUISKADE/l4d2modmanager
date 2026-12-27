using L4D2Mods.Core.Environment;
using L4D2Mods.Infrastructure.Persistence;

namespace L4D2Mods.Infrastructure.Optimization;

// Game data and journals can live on different volumes. Promotion and backups on
// the game volume use renames, so charge newly staged payloads only once.
internal sealed class PluginWriteSpace(IDiskSpaceProbe? probe)
{
    private readonly DiskSpaceEstimator _estimator = new(probe);

    public void Check(GameInstallation game, string work, int records, long payload)
    {
        long config = new FileInfo(game.AddonListPath).Length;
        // Include the configuration rewrite, snapshot, and both versions of the
        // manifest/journal while replacing them. The estimator adds a per-volume margin.
        var metadata = 64 * 1024L + 4096L * records;
        var required = _estimator.Evaluate([
            new() { Path = game.AddonsRoot, Role = DiskSpaceRole.Staging,
                Bytes = DiskSpaceEstimator.SaturatingAdd(payload, DiskSpaceEstimator.SaturatingAdd(config, metadata)) },
            new() { Path = work, Role = DiskSpaceRole.Backup,
                Bytes = DiskSpaceEstimator.SaturatingAdd(config, 2 * metadata) },
        ]);
        if (!required.HasSufficientSpace)
        {
            var full = required.Volumes.First(v => !v.HasSufficientSpace);
            throw new IOException($"磁盘空间不足，已停止本次操作。卷 {full.VolumeRoot} 还需要 {DiskSpaceEstimator.FormatBytes(full.DeficitBytes)} 可用空间。");
        }
    }
}
