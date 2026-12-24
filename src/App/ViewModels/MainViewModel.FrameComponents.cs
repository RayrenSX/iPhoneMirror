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

    private readonly bool _mfgEnabledAtStartup = DlssCompatibility.Enabled;
    private bool _mfgImporting;
    private string? _mfgStatusKey;
    public bool CanImportMfg => !_mfgImporting && !DlssCompatibility.Enabled;
    public bool CanToggleMfg => !_mfgImporting && (DlssCompatibility.Enabled || DlssCompatibility.Installed);
    public string MfgAction => LocalizationService.Get(DlssCompatibility.Enabled ? "MfgDisable" : "MfgEnable");
    public string MfgStatus => LocalizationService.Get(_mfgStatusKey ??
        (DlssCompatibility.Loaded ? "MfgLoaded" : DlssCompatibility.Enabled ? "MfgPending" :
            DlssCompatibility.Installed ? "MfgReady" : "MfgMissing"));

    private void NotifyMfg()
    {
        OnPropertyChanged(nameof(CanImportMfg));
        OnPropertyChanged(nameof(CanToggleMfg));
        OnPropertyChanged(nameof(MfgAction));
        OnPropertyChanged(nameof(MfgStatus));
    }

    internal async Task ImportMfgAsync(string path)
    {
        if (_disposed || !CanImportMfg) return;
        _mfgImporting = true;
        _mfgStatusKey = "VerifyingDownload";
        NotifyMfg();
        try
        {
            var token = _shutdownCancellation.Token;
            await Task.Run(() => DlssCompatibility.ImportAsync(path, token), token);
            _mfgStatusKey = DlssCompatibility.Loaded ? "MfgRestart" : null;
        }
        catch (OperationCanceledException) { _mfgStatusKey = null; }
        catch (Exception error)
        {
            _mfgStatusKey = "MfgInvalid";
            DiagnosticLogger.ExceptionOnce("mfg-import", "components", "mfg_import_failed", error);
        }
        finally
        {
            _mfgImporting = false;
            if (!_disposed) NotifyMfg();
        }
    }

    internal void ToggleMfg(bool enable)
    {
        if (_disposed || !CanToggleMfg || enable == DlssCompatibility.Enabled) return;
        try
        {
            DlssCompatibility.SetEnabled(enable);
            _mfgStatusKey = "MfgRestart";
        }
        catch (Exception error)
        {
            _mfgStatusKey = "MfgError";
            DiagnosticLogger.ExceptionOnce("mfg-toggle", "components", "mfg_toggle_failed", error);
        }
        NotifyMfg();
    }

    private void NotifyFrameDownload()
    {
        NotifyMfg();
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
            // The optional proxy must load before the first DLSS capability query.
            try
            {
                await Task.Run(() => DlssCompatibility.LoadIfEnabled(_mfgEnabledAtStartup), request.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _mfgStatusKey = "MfgError";
                DiagnosticLogger.ExceptionOnce("mfg-load", "components", "mfg_load_failed", error);
            }
            request.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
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
