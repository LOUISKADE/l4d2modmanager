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
        if (!CanDownload || Desktop.Release is not { } release) return;
        _installWritable = _canInstallInPlace();
        if (!CanInstallInPlace)
        {
            _phase = Phase.Checked;
            Refresh();
            return;
        }
        ClearNotice();
        var cts = Begin(Phase.Downloading);
        DirectoryInfo? directory = null;
        UpdateArchive? pending = null;
        try
        {
            directory = _createTempDirectory();
            var progress = new Progress<DownloadProgress>(value =>
            {
                if (_active != cts || _phase != Phase.Downloading) return;
                _progress = value;
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(Percent));
                OnPropertyChanged(nameof(IsIndeterminate));
            });
            var package = await Desktop.Operations.Download(release, directory.FullName, progress, cts.Token);
            _phase = Phase.Verifying;
            Refresh();
            pending = await UpdateArchive.CaptureDownloadAsync(directory, package, release, Desktop.Target);
            cts.Token.ThrowIfCancellationRequested();
            if (pending is null) throw new InvalidDataException();
            await Desktop.Operations.Verify(package.Path, release.Version, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            Desktop.Archive = pending;
            Desktop.Rejected = false;
            pending = null;
            _phase = Phase.Checked;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Desktop.ForgetArchive();
            _phase = Phase.Canceled;
        }
        catch (InvalidDataException)
        {
            Desktop.Rejected = true;
            _detail = () => Loc.Pick("更新包未通过核验，已暂停安装。请重新下载。",
                "Package verification failed. Download again.");
            _phase = Phase.Failed;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAt = (ex as ReleaseRateLimitException)?.RetryAt;
            _detail = () => RateLimitStatus(retryAt);
            _phase = Phase.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            _detail = () => Loc.Pick("下载失败，未安装。请检查网络和可用空间后重试。",
                "Download failed. Check your connection and free space, then retry.");
            _phase = Phase.Failed;
        }
        catch (Exception ex)
        {
            Desktop.Rejected = true;
            _detail = () => ex.Message;
            _phase = Phase.Failed;
        }
        finally
        {
            pending?.Clean();
            if (!Desktop.IsVerified && pending is null && directory is not null)
            {
                try
                {
                    directory.Refresh();
                    if (directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        directory.Delete(recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            End(cts);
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
        Desktop.ForgetArchive();
        Desktop.Rejected = false;
        SelectionChanged();
    }

    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!CanRestart || Desktop.Release is not { } release || Desktop.Archive is not { } archive) return;
        _installWritable = _canInstallInPlace();
        if (!CanInstallInPlace)
        {
            _phase = Phase.Checked;
            Refresh();
            return;
        }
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
