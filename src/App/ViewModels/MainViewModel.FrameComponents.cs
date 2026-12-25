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
    private Task? _frameLoadTask;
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

    private readonly DlssCompatibility _mfg = DlssCompatibility.Default;
    private bool _mfgImporting;
    private string? _mfgStatusKey;
    internal bool MfgEnabled => _mfg.Enabled;
    public bool CanImportMfg => !_mfgImporting && !MfgEnabled;
    public bool CanToggleMfg => !_mfgImporting && (MfgEnabled || _mfg.Installed);
    public string MfgAction => LocalizationService.Get(MfgEnabled ? "MfgDisable" : "MfgEnable");
    private string MfgStatusKey
    {
        get
        {
            if (_mfgStatusKey is not null) return _mfgStatusKey;
            if (_mfg.IsLoaded)
            {
                if (!MfgEnabled) return "MfgDisableRestart";
                if (_framesReady && _adaptersReady && !HasDlss) return "MfgUnsupported";
                return "MfgLoaded";
            }
            if (_mfg.RecoveredFromIncompleteInit) return "MfgRecovered";
            if (MfgEnabled)
            {
                return _mfg.LastOutcome switch
                {
                    DlssCompatibilityOutcome.PackageMissing => "MfgPackageMissing",
                    DlssCompatibilityOutcome.VerificationFailed => "MfgVerifyFailed",
                    DlssCompatibilityOutcome.StateWriteFailed or
                    DlssCompatibilityOutcome.AccessFailed or
                    DlssCompatibilityOutcome.LoadFailed => "MfgLoadFailed",
                    _ => !_mfg.Installed ? "MfgPackageMissing" : "MfgPending"
                };
            }
            return _mfg.Installed ? "MfgReady" : "MfgMissing";
        }
    }
    public string MfgStatus => LocalizationService.Get(MfgStatusKey);
    public string MfgMultiplierDescription => MfgStatusKey == "MfgLoaded"
        ? LocalizationService.Get("MfgMultiplierDescription") : string.Empty;

    private static string MapMfgFailureStatus(DlssCompatibilityOutcome outcome, Exception error) => outcome switch
    {
        DlssCompatibilityOutcome.PackageMissing => "MfgPackageMissing",
        DlssCompatibilityOutcome.VerificationFailed => "MfgVerifyFailed",
        DlssCompatibilityOutcome.StateWriteFailed or
        DlssCompatibilityOutcome.AccessFailed or
        DlssCompatibilityOutcome.LoadFailed => "MfgLoadFailed",
        _ => error switch
        {
            FileNotFoundException => "MfgPackageMissing",
            InvalidDataException => "MfgVerifyFailed",
            _ => "MfgLoadFailed"
        }
    };

    private void NotifyMfg()
    {
        OnPropertyChanged(nameof(CanImportMfg));
        OnPropertyChanged(nameof(CanToggleMfg));
        OnPropertyChanged(nameof(MfgAction));
        OnPropertyChanged(nameof(MfgStatus));
        OnPropertyChanged(nameof(MfgMultiplierDescription));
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
            await Task.Run(() => _mfg.ImportAsync(path, token), token);
            _mfgStatusKey = _mfg.IsLoaded ? "MfgRestart" : null;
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
        if (_disposed || !CanToggleMfg || enable == MfgEnabled) return;
        try
        {
            _mfg.SetEnabled(enable);
            _mfgStatusKey = !enable && _mfg.IsLoaded ? "MfgDisableRestart" : "MfgRestart";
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

    internal Task LoadFrameComponentsAsync(bool download)
    {
        if (_disposed || _framesReady) return Task.CompletedTask;
        if (_frameDownload is not null)
        {
            if (download) _frameDownload.Cancel();
            return _frameLoadTask ?? Task.CompletedTask;
        }

        var task = LoadFrameComponentsCoreAsync(download);
        _frameLoadTask = task;
        return task;
    }

    private async Task LoadFrameComponentsCoreAsync(bool download)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCancellation.Token);
        _frameDownload = request;
        _framePercent = 0;
        _frameStatusKey = download && !FrameComponents.OfflineOnly ? "FrameDownloading" : "VerifyingDownload";
        NotifyFrameDownload();
        DlssCompatibility.InitializationAttempt? mfgAttempt = null;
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
                mfgAttempt = await Task.Run(_mfg.BeginStartupLoad, request.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _mfgStatusKey = MapMfgFailureStatus(_mfg.LastOutcome, error);
                DiagnosticLogger.ExceptionOnce("mfg-load", "components", "mfg_load_failed", error);
            }
            if (_mfg.RecoveredFromIncompleteInit) _mfgStatusKey = null;
            request.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
            if (_mfg.IsLoaded && (mfgAttempt is null || !_mfg.AttachFirstGenerationLifecycle()))
            {
                _mfgStatusKey = "MfgError";
                NotifyMfg();
                // The optional DLL cannot be unloaded safely. Do not start the runtime
                // in this process without both probe and first-generation guards.
                throw new InvalidOperationException("DLSS compatibility lifecycle guard unavailable.");
            }
            if (mfgAttempt is not null && _mfgStatusKey == "MfgError") _mfgStatusKey = null;
            if (NativeCore.im_set_frame_runtime(path) != 0) throw new InvalidOperationException("Frame runtime rejected.");
            if (_adapterProbe is not null) _adaptersReady = false;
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
            _adaptersReady = false;
            if (!_disposed) await ProbeInterpolationAdaptersAsync();
            if (_mfg.IsLoaded && _adaptersReady && !HasDlss)
                DiagnosticLogger.Warning("components", "mfg_unsupported", ("has_nvidia", HasNvidiaAdapter));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _frameStatusKey = null; }
        catch (Exception error)
        {
            _frameStatusKey = "FrameDownloadFailed";
            DiagnosticLogger.ExceptionOnce("frames-install", "components", "frame_install_failed", error);
        }
        finally
        {
            mfgAttempt?.Complete(request.IsCancellationRequested ? "cancelled" : "probe_completed");
            _frameDownload = null;
            _frameLoadTask = null;
            if (!_disposed) NotifyFrameDownload();
        }
    }
}
