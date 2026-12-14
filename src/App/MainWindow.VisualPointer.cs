using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Localization;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private BluetoothVisualPointerSynchronizer? _visual;
    private (string Device, ulong Session, uint Width, uint Height, int Rotation, nint Window, long InputGeneration) _visualSource;
    private int _visualVersion;
    private long _lastVisualNotice;
    private string? _visualNoticeKey;

    private void VisualNotice(string key, nint window, string device, bool overlay)
    {
        if (_shutdownStarted || _bossKeyHidden || !_viewModel.VisualPointer) return;
        var now = Environment.TickCount64;
        var elapsed = now - _lastVisualNotice;
        var lostTap = key == "VisualTapCancelled";
        if (_visualNoticeKey == "VisualTapCancelled" && !lostTap && elapsed < 1800) return;
        _viewModel.VisualMessage = LocalizationService.Get(key);
        if (!overlay || window == 0 || (_visualNoticeKey == key && elapsed < 4000)) return;
        _lastVisualNotice = now;
        _visualNoticeKey = key;
        var version = _visualVersion;
        ShowPreviewFeedback(window, key, device, () => version == _visualVersion && _viewModel.VisualPointer &&
            _viewModel.VisualMessage == LocalizationService.Get(key));
    }

    private void ResetVisualPointer()
    {
        _viewModel.VisualMessage = "";
        if (_visual is not { } worker) return;
        Interlocked.Increment(ref _visualVersion);
        _visual = null;
        _ = worker.DisposeAsync().AsTask();
        _ = _viewModel.SendBluetoothMouseAsync(0, 0, expectedTargetDeviceUdid: _visualSource.Device);
    }

    private void UpdateVisualPointer(PreviewPointerEventArgs input, string device, uint width, uint height,
        (double X, double Y) point)
    {
        var handle = _viewModel.GetDeviceSessionHandle(device);
        // The send guard belongs to one keyboard focus generation. Reacquire it
        // after returning from another window, even on the same stream.
        var window = GetControlKeyboardWindow(device);
        var source = (device, handle, width, height, input.Rotation, window, Volatile.Read(ref _keyboardInputGeneration));
        if (_visualSource != source)
        {
            ResetVisualPointer();
            _visualNoticeKey = null;
            _visualSource = source;
        }
        if (!_viewModel.CanCopyDeviceScreenText(device, handle))
        {
            if (_visual != null) ResetVisualPointer();
            VisualNotice("VisualNoFrame", window, device, input.Kind == PreviewPointerKind.ButtonDown);
            return;
        }
        if (_visual == null)
        {
            VisualNotice("VisualLocating", window, device, true);
            var version = _visualVersion;
            // Use the native scaler to keep feedback latency and frame allocations
            // bounded on high-resolution iPad streams.
            // Pointer events use the displayed aspect ratio. The native
            // screenshot and measured movement use the unrotated video.
            var (rawWidth, rawHeight) = (input.Rotation & 1) == 0 ? (width, height) : (height, width);
            var scale = Math.Min(1.0, 1080.0 / Math.Max(rawWidth, rawHeight));
            var capture = _viewModel.CreateDeviceScreenshotCapture(device,
                Math.Max(1, (uint)Math.Round(rawWidth * scale)), Math.Max(1, (uint)Math.Round(rawHeight * scale)));
            int diagnosticCount = 0;
            var session = _viewModel.CaptureBluetoothInputSendGuard();
            var focus = CapturePointerSendGuard(window);
            var prefs = _viewModel.ControlPreferencesFor(device);
            bool Current() => version == Volatile.Read(ref _visualVersion) && session() && focus();
            _visual = new BluetoothVisualPointerSynchronizer(
                () => Current() && _viewModel.CanCopyDeviceScreenText(device, handle) ? capture() : null,
                async (reports, cancellation) =>
                {
                    foreach (var report in reports)
                    {
                        if (!Current() || cancellation.IsCancellationRequested) return false;
                        await _viewModel.SendBluetoothMouseAsync(report.Dx, report.Dy, report.Buttons, report.Wheel,
                            device, Current, preserveButtonTransitions: true);
                        await Task.Delay(9, cancellation);
                    }
                    return Current();
                },
                (dx, dy) =>
                {
                    var mapped = BluetoothMouseOrientationMapper.Map(dx, dy, rawWidth, rawHeight, 0,
                        (BluetoothMouseDirection)prefs.PortraitDirection, (BluetoothMouseDirection)prefs.LandscapeDirection,
                        prefs.ReverseHorizontal, prefs.ReverseVertical);
                    return ((int)Math.Round(mapped.X), (int)Math.Round(mapped.Y));
                },
                message =>
                {
                    if (diagnosticCount++ < 12)
                        Dispatcher.InvokeAsync(() => _viewModel.AddDiagnosticLog(message));
                    var key = message.Split(' ', 2)[0] switch
                    {
                        "follow_visual_settled" or "follow_visual_click" or "follow_visual_recovered" => "VisualReady",
                        "follow_visual_tap_cancelled" => "VisualTapCancelled",
                        "follow_visual_stalled" when message.EndsWith("reason=resolution", StringComparison.Ordinal)
                            => "VisualResolution",
                        "follow_visual_lost" or "follow_visual_failed" or "follow_visual_acquire_failed"
                            or "follow_visual_stalled" or "follow_visual_swipe_cancelled" => "VisualLost",
                        _ => null
                    };
                    if (key != null) Dispatcher.InvokeAsync(() =>
                    {
                        if (version == _visualVersion)
                            VisualNotice(key, window, device, key != "VisualReady");
                    });
                });
        }
        var target = BluetoothMouseOrientationMapper.MapNormalized(point.X, point.Y, width, height,
            input.Rotation, BluetoothMouseDirection.Up, BluetoothMouseDirection.Up, false, false);
        _visual.UpdateTarget(target.X, target.Y, input.Kind switch
        {
            PreviewPointerKind.ButtonDown => true,
            PreviewPointerKind.ButtonUp => false,
            _ => null
        });
    }
}
