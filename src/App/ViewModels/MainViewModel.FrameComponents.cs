using System.IO;
using System.Windows;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private readonly string _frameCacheRoot = FrameComponents.CacheRoot;
    private bool _framesReady;
    private CancellationTokenSource? _frameDownload;
    private string? _frameStatusKey;
    private int _framePercent;

    public Visibility FrameDownloadVisibility => _framesReady ? Visibility.Collapsed : Visibility.Visible;
    public string FrameDownloadAction => LocalizationService.Get(_frameDownload is not null ? "Cancel" :
        FrameComponents.OfflineOnly ? "FrameOfflineInstallButton" : "FrameDownloadButton");
    public string FrameDownloadDescription => FrameComponents.OfflineOnly
        ? LocalizationService.Format("FrameOfflineInstallDescription", FrameComponents.Package.Name)
        : LocalizationService.Format("FrameDownloadDescription",
            (FrameComponents.Package.Size / 1048576d).ToString("0.0"));
    public string FrameDownloadStatus => _frameStatusKey switch
    {
        null => string.Empty,
        "FrameDownloading" => LocalizationService.Format(_frameStatusKey, _framePercent),
        _ => LocalizationService.Get(_frameStatusKey)
    };

    private void NotifyFrameDownload()
    {
        OnPropertyChanged(nameof(FrameDownloadVisibility));
        OnPropertyChanged(nameof(FrameDownloadAction));
        OnPropertyChanged(nameof(FrameDownloadStatus));
        OnPropertyChanged(nameof(FrameDownloadDescription));
    }

    internal async Task LoadFrameComponentsAsync(bool download)
    {
        if (_disposed || _framesReady) return;
        if (_frameDownload is not null)
        {
            if (download) _frameDownload.Cancel();
            return;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCancellation.Token);
        _frameDownload = request;
        _framePercent = 0;
        _frameStatusKey = download && !FrameComponents.OfflineOnly ? "FrameDownloading" : "VerifyingDownload";
        NotifyFrameDownload();
        try
        {
            var root = _frameCacheRoot;
            var mirrors = (Application.Current as App)?.UpdateSettings.AllowMirrorFallback == true;
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (_frameDownload != request || _frameStatusKey != "FrameDownloading") return;
                _framePercent = (int)(value.Percentage ?? 0);
                OnPropertyChanged(nameof(FrameDownloadStatus));
            });
            IProgress<bool> verifying = new Progress<bool>(_ =>
            {
                if (_frameDownload != request) return;
                _frameStatusKey = "VerifyingDownload";
                OnPropertyChanged(nameof(FrameDownloadStatus));
            });
            var path = await Task.Run(async () =>
            {
                if (!download) return FrameComponents.FindInstalled(root);
                using var client = new GitHubReleaseClient(downloadRoot: Path.Combine(root, "Downloads"));
                return await FrameComponents.InstallAsync(root, FrameComponents.OfflinePackage(), client, mirrors,
                    progress, () => verifying.Report(true), request.Token);
            }, request.Token);
            request.Token.ThrowIfCancellationRequested();
            _frameStatusKey = null;
            if (path is null || _disposed) return;
            if (NativeCore.im_set_frame_runtime(path) != 0) throw new InvalidOperationException("Frame runtime rejected.");
            _framesReady = true;
            foreach (var name in new[] { nameof(HasRifeLite), nameof(HasRife), nameof(RifeLiteLabel), nameof(RifeLabel) })
                OnPropertyChanged(name);
            NotifyInterpolationSettings();
            foreach (var session in _sessions.Values.Where(s => s.HasSession && s.InterpolationEnabled))
            {
                var applied = _core.SetDeviceInterpolation(session.Handle!, session.PreviewInterpolation);
                if (!applied.Success) SetRawSettingsStatus(applied.Message);
            }
            if (_adapterProbe is not null) await _adapterProbe;
            _adapterProbe = null;
            if (!_disposed) await ProbeInterpolationAdaptersAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _frameStatusKey = null; }
        catch (Exception error)
        {
            _frameStatusKey = "FrameDownloadFailed";
            DiagnosticLogger.ExceptionOnce("frames-install", "components", "frame_install_failed", error);
        }
        finally
        {
            _frameDownload = null;
            if (!_disposed) NotifyFrameDownload();
        }
    }
}
