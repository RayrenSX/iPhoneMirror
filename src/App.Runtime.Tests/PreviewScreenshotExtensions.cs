using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static class PreviewScreenshotExtensions
{
    internal static string CaptureScreenshot(this MainViewModel viewModel, string path)
    {
        var source = viewModel.SelectedDevice?.Udid ??
            throw new InvalidOperationException(LocalizationService.Get("ScreenshotNoFrame"));
        return ScreenshotService.CapturePng(viewModel.CreateDeviceScreenshotCapture(source), path);
    }
}
