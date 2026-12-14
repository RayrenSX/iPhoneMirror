using System.Windows;
using System.Runtime.InteropServices;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Localization;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
    private static extern uint ImageClipboardSequence();

    private async void OnClipboardTransfer(object sender, RoutedEventArgs e) =>
        await CopyClipboardAsync(sender == PullImage);

    internal async Task CopyClipboardAsync(bool pull)
    {
        if (!_viewModel.CanTransferClipboard) return;
        var device = _viewModel.SelectedDevice?.Udid;
        var route = device == null ? null : _viewModel.CaptureDirectKeyboardRoute(device, includeTouchOnly: true);
        if (route?.Session is not UsbTouchBridgeHost { SupportsAutomationClipboard: true } bridge)
        {
            _viewModel.ClipboardMessage = LocalizationService.Get("ClipboardRouteRequired");
            return;
        }

        var selection = _viewModel.ClipboardSelectionVersion;
        bool Current() => !_shutdownStarted && selection == _viewModel.ClipboardSelectionVersion &&
            device == _viewModel.SelectedDevice?.Udid && route.IsCurrent();
        _viewModel.CanTransferClipboard = false;
        _viewModel.ClipboardMessage = LocalizationService.Get("ManualClipboardWorking");
        try
        {
            var sequence = ImageClipboardSequence();
            var result = await ManualClipboardTransfer.CopyAsync(pull,
                () => _viewModel.ImageClipboard && bridge.SupportsClipboardImages,
                Current, () => sequence == ImageClipboardSequence(),
                (kind, data, current) => bridge.AutomationClipboardAsync(kind, data, current, CancellationToken.None),
                _readClipboardText, Clipboard.SetText, Clipboard.GetImage, Clipboard.SetImage);
            if (selection != _viewModel.ClipboardSelectionVersion) return;
            if (result == "ManualClipboardEmpty" && !_viewModel.ImageClipboard)
            {
                if (pull) result = "ClipboardNoText";
                else if (Clipboard.ContainsImage()) result = "ClipboardImageOff";
            }
            _viewModel.ClipboardMessage = LocalizationService.Get(result);
        }
        catch (Exception error)
        {
            _viewModel.AddDiagnosticLog(AppLog.Event("manual_clipboard_failed", ("error", error.GetType().Name)));
            if (selection == _viewModel.ClipboardSelectionVersion)
                _viewModel.ClipboardMessage = LocalizationService.Get(Current() ? "ManualClipboardFailed" : "ManualClipboardChanged");
        }
        finally { _viewModel.CanTransferClipboard = true; }
    }

    private async Task<bool> TransferClipboardImageAsync(DirectKeyboardRoute route, string operation, Func<bool> guard)
    {
        if (!_viewModel.ImageClipboard || route.Session is not UsbTouchBridgeHost { SupportsClipboardImages: true } bridge)
            return false;
        bool Current() => route.IsCurrent() && guard() && _viewModel.ImageClipboard;
        try
        {
            if (!Current()) return false;
            var sequence = ImageClipboardSequence();
            string? payload = null;
            if (operation != "read_image")
            {
                var image = Clipboard.GetImage();
                if (image == null) return false;
                payload = ManualClipboardTransfer.EncodeImage(image);
            }
            var result = await bridge.AutomationClipboardAsync(operation, payload, Current, CancellationToken.None);
            if (!Current()) return false;
            if (operation == "read_image")
            {
                if (string.IsNullOrEmpty(result) || ImageClipboardSequence() != sequence) return false;
                var image = ManualClipboardTransfer.DecodeImage(result);
                if (!Current() || ImageClipboardSequence() != sequence) return false;
                Clipboard.SetImage(image);
            }
            return true;
        }
        catch (Exception ex)
        {
            _viewModel.AddDiagnosticLog(AppLog.Event("clipboard_image_failed", ("error", ex.GetType().Name)));
            return false;
        }
    }
}
