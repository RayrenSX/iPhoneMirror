using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private readonly HashSet<(string Device, byte Button)> _mouseShortcutButtons = [];
    private readonly SemaphoreSlim _systemShortcutGate = new(1, 1);
    // Indigo recognises an edge contact when its down starts within 0.5% of the edge.
    private static readonly TouchGesture SwipeBackGesture = new(Guid.NewGuid(), MappedTouchAction.Swipe,
        0.002, 0.5, 0.7, 0.5, 240);

    private bool IsIPadControlTarget(string? target) =>
        ControlTargetProductType(target)?.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) == true;

    private string? ControlTargetProductType(string? target)
    {
        // An independent preview can control a different device from the
        // current selection in the main window.
        var device = _viewModel.Devices.FirstOrDefault(candidate =>
            Models.DeviceViewModel.UdidEquals(candidate.Udid, target));
        if (device is null && Models.DeviceViewModel.UdidEquals(
                _viewModel.SelectedDevice?.Udid, target)) device = _viewModel.SelectedDevice;
        return device?.ProductType;
    }

    private bool MatchesSwipeBackMouseBinding(byte button) =>
        _bluetoothShortcuts.TryGetValue(BluetoothShortcutAction.SwipeBack, out var shortcut) &&
        shortcut.IsMouse && shortcut.VirtualKey == MouseShortcutVirtualKey(button) &&
        shortcut.Modifiers == _keyboardRouter.PressedModifiers;

    private bool TryHandleIndependentSwipeBack(nint window, PreviewPointerEventArgs input)
    {
        if (window != _activeControlWindow || !MatchesSwipeBackMouseBinding(2)) return false;
        return TryHandlePointerShortcut(input, _activeControlUdid);
    }

    private void QueueSwipeBackShortcut(Func<bool> available)
    {
        var target = ActiveInputDeviceUdid;
        var canSend = CapturePointerSendGuard(GetControlKeyboardWindow(target));
        var bindingGeneration = _keyboardShortcutGeneration;
        // Capture the connection at button/key down. The same device may
        // reconnect while either the dispatcher or the system shortcut gate is busy.
        var route = _viewModel.CaptureNavigationRoute(target,
            () => canSend() && bindingGeneration == Volatile.Read(ref _keyboardShortcutGeneration));
        if (route is null) return;

        var (tap, readFrame, tablet) = CaptureSwipeBackTarget(route);
        QueueKeyboardShortcut(() => _ = SendSwipeBackAsync(route, tap, readFrame, tablet), available);
    }

    private (MappedTouchRoute? Tap, Func<VideoFrame?>? ReadFrame, bool Tablet) CaptureSwipeBackTarget(MappedTouchRoute route)
    {
        var session = _viewModel.GetDeviceSessionHandle(route.Target);
        var tablet = IsIPadControlTarget(route.Target);
        MappedTouchRoute? tap = null;
        Func<VideoFrame?>? readFrame = null;
        if (_viewModel.CanCopyDeviceScreenText(route.Target, session))
        {
            tap = _viewModel.CaptureNavigationRoute(route.Target,
                () => route.IsCurrent() && _viewModel.CanCopyDeviceScreenText(route.Target, session), edgeSwipe: false);
            var needsOrientation = tablet && _viewModel.UsesIndigoTouch(route.Target);
            var captureFrame = _viewModel.CreateDeviceScreenshotCapture(route.Target, 960, 960,
                includeOrientation: needsOrientation);
            readFrame = () =>
            {
                var picture = captureFrame();
                // Without the current landscape direction there is no safe
                // absolute location for a button tap on this transport.
                return needsOrientation && picture is { } frame && frame.Width > frame.Height &&
                    frame.DeviceOrientationTurns is not (1 or 3) ? null : picture;
            };
        }
        return (tap, readFrame, tablet);
    }

    private async Task<bool> ExecuteSwipeBackAsync(MappedTouchRoute route, MappedTouchRoute? tap,
        Func<VideoFrame?>? readFrame, bool tablet, CancellationToken token)
    {
        if (!route.IsCurrent()) return false;
        ((double X, double Y)? Button, int? Orientation) reading = default;
        if (tap?.IsCurrent() == true && readFrame is not null)
            reading = await ReadBackButtonAsync(readFrame, tablet).WaitAsync(token);

        if (!route.IsCurrent()) return false;
        var useTap = reading.Button.HasValue && tap?.IsCurrent() == true;
        var gesture = useTap && reading.Button is { } point
            ? SwipeBackGesture with { Action = MappedTouchAction.Tap, X = point.X, Y = point.Y }
            : SwipeBackGesture;
        var destination = useTap ? tap! : route;
        if (reading.Orientation is { } turns)
            destination = destination with
            {
                Transform = (x, y) => BluetoothMouseOrientationMapper.ApplyAbsoluteQuarterTurn(x, y, turns),
            };
        if (!await _mappingExecutor.ExecuteGestureAsync(gesture, destination, token)) return false;
        _viewModel.AddDiagnosticLog(AppLog.Event("system_shortcut_sent",
            ("action", nameof(BluetoothShortcutAction.SwipeBack)), ("device", AppLog.Device(route.Target)),
            ("method", useTap ? "back_button" : "edge_swipe")));
        return true;
    }

    private async Task SendSwipeBackAsync(MappedTouchRoute route, MappedTouchRoute? tap,
        Func<VideoFrame?>? readFrame, bool tablet)
    {
        await _systemShortcutGate.WaitAsync();
        try
        {
            if (_shortcutSettingsWindow is null) await ExecuteSwipeBackAsync(route, tap, readFrame, tablet, default);
        }
        catch (OperationCanceledException) when (!route.IsCurrent()) { }
        catch (Exception error)
        {
            _viewModel.AddDiagnosticLog(AppLog.Event("system_shortcut_failed",
                ("action", nameof(BluetoothShortcutAction.SwipeBack)), ("device", AppLog.Device(route.Target)),
                ("error", AppLog.Error(error))));
        }
        finally { _systemShortcutGate.Release(); }
    }

    private static async Task<((double X, double Y)? Button, int? Orientation)> ReadBackButtonAsync(
        Func<VideoFrame?> readFrame, bool tablet)
    {
        try
        {
            return await Task.Run<((double X, double Y)? Button, int? Orientation)>(() =>
            {
                if (readFrame() is not { } frame) return default;
                var turns = tablet && frame.DeviceOrientationTurns is { } orientation &&
                    (orientation % 2 == 1) == (frame.Width > frame.Height) ? orientation : (int?)null;
                return (BackButtonRecognition.Find(frame, tablet), turns);
            }).WaitAsync(TimeSpan.FromMilliseconds(160));
        }
        catch (TimeoutException) { return default; }
        catch (InvalidOperationException) { return default; }
        catch (System.IO.InvalidDataException) { return default; }
    }

    private bool TryHandlePointerShortcut(PreviewPointerEventArgs e, string? udid)
    {
        // Side buttons belong to shortcuts only. Consume unbound clicks too,
        // so USB does not turn them into touches or release an active drag.
        var sideButton = e.Button is 8 or 16;
        var identity = (udid?.ToUpperInvariant() ?? string.Empty, e.Button);
        if (e.Kind == PreviewPointerKind.Reset)
        {
            _mouseShortcutButtons.RemoveWhere(item => item.Device == identity.Item1);
            return false;
        }
        if (e.Kind == PreviewPointerKind.ButtonUp)
            return _mouseShortcutButtons.Remove(identity) || sideButton;
        if (e.Kind != PreviewPointerKind.ButtonDown ||
            !CanForwardControlKeyboard(udid, GetControlKeyboardWindow(udid))) return sideButton;
        if (_mouseShortcutButtons.Contains(identity)) return true;
        if (MatchesSwipeBackMouseBinding(e.Button) && _viewModel.IsUsbControlTarget(udid) &&
            e.SourceWidth > 0 && e.SourceHeight > 0 && MapPointerToNormalized(e, e.SourceWidth, e.SourceHeight) is null)
            return sideButton;
        if (!TryHandleMouseShortcut(e.Button)) return sideButton;
        // Swallow the matching release even if the user releases Ctrl/Alt
        // first. Otherwise a navigation click can release an unrelated touch.
        _mouseShortcutButtons.Add(identity);
        return true;
    }

    private SemaphoreSlim KeyboardSessionGate(DirectKeyboardRoute route) =>
        _viewModel.DeviceInput.KeyboardGate(route);

    private async Task SendRoutedKeyboardAsync(DirectKeyboardRoute route, byte modifiers,
        byte[] usages, Func<bool> canSend)
    {
        var gate = KeyboardSessionGate(route);
        await gate.WaitAsync();
        try
        {
            if (canSend() && route.IsCurrent()) await route.SendAsync(modifiers, usages, canSend);
        }
        finally { gate.Release(); }
    }

    private async Task SendUsbSystemShortcutAsync(byte usage, DirectKeyboardRoute route,
        Func<bool> canSend)
    {
        // Globe is a Consumer-page control, not a keyboard modifier bit.
        // Keep the complete system chord on one ordered Indigo connection.
        const ushort page = CoreDeviceTouchProtocol.IndigoConsumerUsagePage;
        const ushort globe = CoreDeviceTouchProtocol.GlobeKeyboardLayoutUsage;
        if (route.SendButtonAsync is null) return;
        try
        {
            await route.SendButtonAsync(page, globe, "down", canSend);
            // The bridge also preserves these intervals at the actual send
            // boundary if host frames were queued behind a slow operation.
            await Task.Delay(60);
            if (!canSend()) return;
            await route.SendButtonAsync(CoreDeviceTouchProtocol.IndigoKeyboardUsagePage, usage, "down", canSend);
            await Task.Delay(80);
        }
        finally
        {
            // Both releases must be attempted even if either transport call
            // fails, and neither may inherit the expired focus guard.
            try { await route.SendButtonAsync(CoreDeviceTouchProtocol.IndigoKeyboardUsagePage, usage, "up", null); }
            finally
            {
                await Task.Delay(20);
                await route.SendButtonAsync(page, globe, "up", null);
            }
        }
    }
}
