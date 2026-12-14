using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;
using Microsoft.Win32;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private Task CaptureScreenshotAsync() => CaptureSelectedScreenshotAsync(ScreenshotAction.SaveAs);

    private Task CaptureSelectedScreenshotAsync(ScreenshotAction action)
    {
        var source = _mediaCastActive && _viewModel.IsMediaCastSelected
            ? DeviceViewModel.MediaCastUdid : _viewModel.SelectedDevice?.Udid;
        return CaptureSourceScreenshotAsync(source, null, action);
    }

    private async Task CaptureSourceScreenshotAsync(string? source, NativePreviewWindow? preview, ScreenshotAction action)
    {
        if (!await _screenshotGate.WaitAsync(0))
        {
            _viewModel.AddUiLog(LocalizationService.Get("ScreenshotBusy"));
            return;
        }
        try
        {
            if (_shutdownStarted || _bossKeyHidden || preview is { Handle: 0 }) return;
            var window = preview?.Handle ?? _windowSource?.Handle ?? 0;
            var mediaCast = DeviceViewModel.IsMediaCastUdid(source);
            BitmapSource bitmap;
            if (mediaCast && _mediaCastActive && MediaCastMediaElement.NaturalVideoWidth > 0)
                bitmap = ScreenshotService.CaptureVisual(MediaCastVideoHost);
            else if (source is not null && !mediaCast &&
                     _viewModel.CanCopyDeviceScreenText(source, _viewModel.GetDeviceSessionHandle(source)))
            {
                var readFrame = _viewModel.CreateDeviceScreenshotCapture(source);
                bitmap = await Task.Run(() => ScreenshotService.CaptureBitmap(readFrame));
            }
            else throw new InvalidOperationException(LocalizationService.Get("ScreenshotNoFrame"));

            if (_shutdownStarted || _bossKeyHidden) return;
            if (action == ScreenshotAction.Copy)
            {
                Clipboard.SetImage(bitmap);
                ShowPreviewFeedback(window, "ScreenshotCopied", source, null);
            }
            else
            {
                var saved = await SaveFrozenScreenshotAsync(bitmap, action, preview);
                if (saved is null) return;
                if (action == ScreenshotAction.QuickSave)
                    ShowPreviewFeedback(window, "ScreenshotSavedFormat", source, null, saved);
                else _viewModel.AddUiLog(LocalizationService.Format("ScreenshotSavedFormat", saved));
            }
            _viewModel.AddDiagnosticLog(AppLog.Event("screenshot_complete",
                ("mode", mediaCast ? "media_cast" : "device"), ("action", action), ("success", true)));
        }
        catch (Exception error)
        {
            _viewModel.AddDiagnosticLog(AppLog.Event("screenshot_failed", ("error", AppLog.Error(error))));
            var message = LocalizationService.Format("ScreenshotFailedFormat", error.Message);
            _viewModel.AddUiLog(message);
            if (IsLoaded && !_shutdownStarted)
                AppPromptWindow.Inform(LocalizationService.Get("Screenshot"), message, this);
        }
        finally { _screenshotGate.Release(); }
    }

    private async Task<string?> SaveFrozenScreenshotAsync(BitmapSource bitmap, ScreenshotAction action, NativePreviewWindow? preview)
    {
        var app = Application.Current as App;
        var directory = app?.UpdateSettings.LastScreenshotDirectory;
        bool hasDirectory = !string.IsNullOrWhiteSpace(directory);
        bool missing = hasDirectory && !await Task.Run(() => Path.IsPathFullyQualified(directory!) && Directory.Exists(directory));
        if (_shutdownStarted || _bossKeyHidden) return null;
        var path = ScreenshotService.CreateDefaultPath(hasDirectory && !missing ? directory : null);
        bool prompt = action == ScreenshotAction.SaveAs || missing;
        if (prompt)
        {
            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("ScreenshotSaveTitle"),
                Filter = LocalizationService.Get("ScreenshotPngFilter") + "|JPEG (*.jpg, *.jpeg)|*.jpg;*.jpeg",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = Path.GetDirectoryName(path),
                FileName = Path.GetFileNameWithoutExtension(path),
            };
            if ((preview is { Handle: not 0 } ? dialog.ShowDialog() : dialog.ShowDialog(this)) != true) return null;
            path = dialog.FileName;
        }
        var saved = await Task.Run(() => ScreenshotService.SaveScreenshot(bitmap, path, overwrite: prompt));
        app?.TrySetUpdatePreference(s => s.LastScreenshotDirectory,
            (s, value) => s.LastScreenshotDirectory = value, Path.GetDirectoryName(saved)!);
        return saved;
    }
}
