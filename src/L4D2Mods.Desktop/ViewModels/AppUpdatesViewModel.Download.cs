using System.IO;
using System.Net;
using System.Net.Http;
using CommunityToolkit.Mvvm.Input;
using L4D2Mods.Desktop.Services;
using L4D2Mods.Infrastructure.Updates;

namespace L4D2Mods.Desktop.ViewModels;

public sealed partial class AppUpdatesViewModel
{
    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (!CanDownload) return;
        ClearNotice();
        // ReleaseInfo is immutable. Selection and rechecks stay locked until this batch ends.
        var plan = Components.Where(x => x.IsSelected).ToArray();
        _transfer = plan[0];
        var cts = Begin(Phase.Downloading);
        try
        {
            foreach (var item in plan.Where(x => x.IsVerified))
            {
                _transfer = item;
                _phase = Phase.Verifying;
                Refresh();
                await RequireIntactAsync(item, cts.Token);
            }

            foreach (var item in plan.Where(x => !x.IsVerified))
            {
                _transfer = item;
                try { await DownloadOneAsync(item, cts); }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or UnauthorizedAccessException
                    && !cts.IsCancellationRequested && _phase == Phase.Downloading)
                {
                    var limited = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
                    if (_detail is not null && !limited)
                    {
                        _detail = () => Loc.Pick("两项下载均未完成。请检查网络和可用空间。", "Both downloads failed. Check the network and free space.");
                        break;
                    }
                    _detail = () => limited ? Loc.Pick("下载已限速，请稍后重试。", "Download rate limited. Try later.")
                        : Loc.Pick($"{item.Name}下载失败，可重试未完成项。", $"{item.Name} download failed. Retry unfinished downloads.");
                    if (limited) break;
                }
            }
            cts.Token.ThrowIfCancellationRequested();
            _phase = _detail is null ? Phase.Checked : Phase.Failed;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            foreach (var item in plan) item.ForgetArchive();
            _phase = Phase.Canceled;
        }
        catch
        {
            var failed = _transfer!;
            failed.Rejected = true;
            _detail = () => Loc.Pick($"{failed.Name}更新包未通过核验，已暂停安装。请重新下载。",
                $"{failed.Name} package check failed. Installation paused. Download again.");
            _phase = Phase.Failed;
        }
        finally { End(cts); }
    }

    private async Task DownloadOneAsync(UpdateComponent item, CancellationTokenSource cts)
    {
        _phase = Phase.Downloading;
        _progress = null;
        Refresh();
        var release = item.Release!;
        var directory = Directory.CreateTempSubdirectory("Safehouse-Update-");
        UpdateArchive? pending = null;
        try
        {
            var progress = new Progress<DownloadProgress>(value =>
            {
                if (_active != cts || _phase != Phase.Downloading || _transfer != item) return;
                _progress = value;
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(Percent));
                OnPropertyChanged(nameof(IsIndeterminate));
            });
            var package = await item.Operations.Download(release, directory.FullName, progress, cts.Token);
            _phase = Phase.Verifying;
            Refresh();
            // Capture even if canceled after the final write, so we can clean just our file.
            pending = await Task.Run(() => UpdateArchive.Capture(directory, package, release, item.Target));
            cts.Token.ThrowIfCancellationRequested();
            if (pending is null) throw new InvalidDataException();
            await item.Operations.Verify(package.Path, release.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            item.Archive = pending;
            item.Rejected = false;
            pending = null;
        }
        finally
        {
            pending?.Clean();
            if (!item.IsVerified && pending is null)
            {
                try
                {
                    directory.Refresh();
                    if (directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        directory.Delete(recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task RequireIntactAsync(UpdateComponent item, CancellationToken token)
    {
        var archive = item.Archive!;
        var intact = await Task.Run(archive.IsIntact, token);
        token.ThrowIfCancellationRequested();
        if (intact) return;
        item.ForgetArchive();
        throw new InvalidDataException(Loc.Pick("已验包发生变化，请重新下载。", "The verified file changed. Download again."));
    }

    [RelayCommand]
    private void Discard()
    {
        if (!CanDiscard) return;
        foreach (var item in Components) item.ForgetArchive();
        SelectionChanged();
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!CanRestart || Desktop.Release is not { } release || Desktop.Archive is not { } archive) return;
        _transfer = Desktop;
        var cts = Begin(Phase.Verifying);
        try
        {
            await RequireIntactAsync(Desktop, cts.Token);
            await Desktop.Operations.Verify(archive.FilePath, release.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            _phase = Phase.Handoff;
            Refresh();
            await _handoff(archive.FilePath, release.Version);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { _phase = Phase.Canceled; }
        catch (Exception ex)
        {
            if (_phase == Phase.Verifying) Desktop.Rejected = true;
            if (Desktop.Rejected || !File.Exists(archive.FilePath)) Desktop.ForgetArchive();
            _detail = () => ex.Message;
            _phase = Phase.Failed;
        }
        finally { End(cts); }
    }
}
