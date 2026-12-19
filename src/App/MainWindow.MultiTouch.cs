using System.Windows.Input;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Windows;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private Models.DeviceControlPreferences PreviewTouchPreferences(string udid)
    {
        var preferences = _viewModel.ControlPreferencesFor(udid);
        if (!IsIPadControlTarget(udid)) return preferences;
        return preferences.ForTabletFrame(Interop.NativeCore.GetFrameOrientation(
            _viewModel.GetDeviceSessionHandle(udid)));
    }

    private sealed class PreviewTouchContact(MappedTouchRoute route, double x, double y)
    {
        internal readonly MappedTouchRoute Route = route;
        internal double X = x, Y = y;
        internal bool Pressed = true, MovePending, MoveDraining;
        internal volatile bool Cancelled;
        internal NativePreviewWindow? Background;
        internal long LastInput = Environment.TickCount64;
    }

    private readonly Dictionary<string, Dictionary<(nint Window, long Id), PreviewTouchContact>> _previewTouches =
        new(StringComparer.OrdinalIgnoreCase);

    // Negative IDs keep mouse gestures distinct from every Windows touch ID.
    private const long MultiFingerMouse = -1, BackgroundMouse = -2;

    private bool TryHandleMultiFingerMouse(PreviewPointerEventArgs input, string udid, UsbTouchPointerState state)
    {
        if (input.Kind != PreviewPointerKind.Move && input.Button != 1) return false;
        var window = GetControlKeyboardWindow(udid);
        var key = (window, MultiFingerMouse);
        if (_previewTouches.TryGetValue(udid, out var touches) && touches.ContainsKey(key))
        {
            _ = HandlePreviewTouchAsync(input, udid, mouseWindow: window);
            return true;
        }
        if (input.Kind != PreviewPointerKind.ButtonDown || state.Pressed) return false;
        var modifiers = _keyboardRouter.PressedModifiers;
        // Hook-owned modifiers may be buffered and therefore invisible to WPF.
        if (modifiers == 0 || !_keyboardRouter.RouteShortcutTrigger((int)KeyboardShortcut.MouseLeft))
        {
            if ((Keyboard.Modifiers & (ModifierKeys.Windows | ModifierKeys.Alt)) != 0 ||
                _mappingWindow?.IsEditing == true || _shortcutSettingsWindow is not null || _mappingCapture.Waiting)
                return false;
            const int mkShift = 4, mkControl = 8;
            modifiers = ((input.MouseKeys & mkShift) != 0 ? KeyboardShortcut.Shift : 0) |
                ((input.MouseKeys & mkControl) != 0 ? KeyboardShortcut.Control : 0);
        }
        if (KeyboardShortcut.TouchShortcut(modifiers) is not { IsBound: true } shortcut) return false;
        var fingers = _bluetoothShortcuts.GetValueOrDefault(BluetoothShortcutAction.TwoFingerTouch) == shortcut ? 2 :
            _bluetoothShortcuts.GetValueOrDefault(BluetoothShortcutAction.ThreeFingerTouch) == shortcut ? 3 : 0;
        if (fingers == 0) return false;
        CancelWheelScroll(state);
        _ = CancelPinchZoomAsync(udid);
        _ = HandlePreviewTouchAsync(input, udid, fingers, window);
        return true;
    }

    private void OnBackgroundPointer(NativePreviewWindow preview, PreviewPointerEventArgs input)
    {
        var target = _secondaryMirrors.DeviceForWindow(preview.Handle);
        if (target is null || !preview.AcceptsBackgroundPointer || !_viewModel.AutomationHumanAllowed(target) ||
            _viewModel.IsWirelessScreenOff(target) || _mappingExecutor.IsBusyFor(target)) return;
        _ = HandlePreviewTouchAsync(input, target, background: preview);
    }

    private void ReleaseBackgroundTouches(NativePreviewWindow? preview = null)
    {
        foreach (var contacts in _previewTouches.Values)
            foreach (var pair in contacts.Where(p => p.Value.Background is { } owner &&
                (preview is null || ReferenceEquals(owner, preview))).ToArray())
            {
                contacts.Remove(pair.Key);
                _ = ReleasePreviewTouchAsync(pair.Value);
            }
    }

    private async Task WatchBackgroundContactAsync(Dictionary<(nint Window, long Id), PreviewTouchContact> contacts,
        (nint Window, long Id) key, PreviewTouchContact contact)
    {
        // A producer may exit between down and up. Never leave the phone pressed indefinitely.
        while (contact.Pressed)
        {
            await Task.Delay(500);
            if (!contacts.TryGetValue(key, out var current) || !ReferenceEquals(current, contact)) return;
            if (contact.Background?.AcceptsBackgroundPointer == true && contact.Route.IsCurrent() &&
                Environment.TickCount64 - contact.LastInput < 10_000) continue;
            contacts.Remove(key);
            await ReleasePreviewTouchAsync(contact);
        }
    }

    private async Task HandlePreviewTouchAsync(PreviewPointerEventArgs input, string udid,
        int fingers = 1, nint mouseWindow = 0, NativePreviewWindow? background = null)
    {
        var kind = input.Kind switch
        {
            PreviewPointerKind.ButtonDown => PreviewPointerKind.TouchDown,
            PreviewPointerKind.ButtonUp => PreviewPointerKind.TouchUp,
            PreviewPointerKind.Move => PreviewPointerKind.TouchMove,
            _ => input.Kind
        };
        var key = mouseWindow != 0 ? (mouseWindow, MultiFingerMouse) :
            input.SourceWindow != 0 ? (input.SourceWindow, (long)input.TouchId) :
            (background?.Handle ?? 0, BackgroundMouse);
        if (!_previewTouches.TryGetValue(udid, out var contacts))
            _previewTouches[udid] = contacts = [];
        contacts.TryGetValue(key, out var contact);
        try
        {
            if (kind == PreviewPointerKind.TouchDown)
            {
                if (contact is not null || contacts.Count >= CoreDeviceTouchProtocol.MaxSlots) return;
                var width = input.SourceWidth != 0 ? input.SourceWidth : _viewModel.SourceVideoWidth;
                var height = input.SourceHeight != 0 ? input.SourceHeight : _viewModel.SourceVideoHeight;
                var mapped = MapPointerToNormalized(input, width, height);
                if (mapped is null) return; // Letterbox bars do not start contacts.
                var sourceWindow = GetControlKeyboardWindow(udid);
                var focus = CapturePointerSendGuard(sourceWindow);
                var session = _viewModel.GetDeviceSessionHandle(udid);
                bool Guard() => contact?.Cancelled != true && GetControlKeyboardWindow(udid) == sourceWindow &&
                    _viewModel.GetDeviceSessionHandle(udid) == session &&
                    (background is null ? focus() : background.Handle == sourceWindow && background.AcceptsBackgroundPointer);
                var preferences = PreviewTouchPreferences(udid);
                var portrait = (BluetoothMouseDirection)preferences.PortraitDirection;
                var landscape = (BluetoothMouseDirection)preferences.LandscapeDirection;
                var reverseX = preferences.ReverseHorizontal;
                var reverseY = preferences.ReverseVertical;
                (double X, double Y) Transform(double x, double y) =>
                    BluetoothMouseOrientationMapper.MapNormalized(x, y, width, height, input.Rotation,
                        portrait, landscape, reverseX, reverseY);
                MappedTouchRoute? route;
                if (fingers > 1)
                {
                    var batch = _viewModel.CaptureMultiFingerRoute(udid, Guard, Transform, fingers);
                    if (batch is null)
                    {
                        ShowPreviewFeedback(sourceWindow, "TouchShortcutUnavailable", udid, null);
                        return;
                    }
                    var radius = .045 * (fingers - 1) * Math.Min(width, height) / Math.Max(1d, width);
                    route = new(udid, batch.IsCurrent,
                        (action, x, y, token) => batch.SendAsync(action, x, y, radius, token),
                        (x, y) => (Math.Clamp(x, radius, 1 - radius), y));
                }
                else route = _viewModel.CaptureTouchRoute(udid, Guard, Transform);
                if (route is null) return;
                var position = route.Transform(mapped.Value.X, mapped.Value.Y);
                contact = new PreviewTouchContact(route, position.X, position.Y) { Background = background };
                contacts.Add(key, contact);
                if (background is not null) _ = WatchBackgroundContactAsync(contacts, key, contact);
                if (contacts.Count == 1 && fingers == 1) RecordWorkflowInput(udid, "down", mapped.Value.X, mapped.Value.Y, input.Rotation);
                else _workflowSessions.Input(udid, "multi", 0, 0);
                await route.SendAsync("down", contact.X, contact.Y, default);
            }
            else if (contact is not null && ReferenceEquals(contact.Background, background))
            {
                contact.LastInput = Environment.TickCount64;
                var width = input.SourceWidth != 0 ? input.SourceWidth : _viewModel.SourceVideoWidth;
                var height = input.SourceHeight != 0 ? input.SourceHeight : _viewModel.SourceVideoHeight;
                var mapped = MapPointerToNormalized(input, width, height);
                if (mapped is { } point)
                    (contact.X, contact.Y) = contact.Route.Transform(point.X, point.Y);
                if (kind == PreviewPointerKind.TouchUp)
                {
                    contacts.Remove(key);
                    // A complete fast click can be queued behind another input write.
                    // Preserve its down/up order. A reset instead cancels the pending down.
                    var release = ReleasePreviewTouchAsync(contact, cancelled: false);
                    RecordWorkflowInput(udid, "up", mapped?.X ?? double.NaN, mapped?.Y ?? double.NaN, input.Rotation);
                    await release;
                }
                else if (kind == PreviewPointerKind.TouchMove)
                {
                    if (mapped is { } move) RecordWorkflowInput(udid, "move", move.X, move.Y, input.Rotation);
                    contact.MovePending = true;
                    if (contact.MoveDraining) return;
                    contact.MoveDraining = true;
                    try
                    {
                        while (contact.Pressed && contact.MovePending)
                        {
                            contact.MovePending = false;
                            await contact.Route.SendAsync("move", contact.X, contact.Y, default);
                        }
                    }
                    finally { contact.MoveDraining = false; }
                }
            }
        }
        catch (Exception error)
        {
            if (contacts.TryGetValue(key, out var failed) && ReferenceEquals(failed, contact))
                _workflowSessions.Input(udid, "reset", 0, 0);
            // Each callback owns only its original contact, even if Windows
            // has already reused the native ID for a new down.
            if (contact is not null)
            {
                if (contacts.TryGetValue(key, out var current) && ReferenceEquals(current, contact))
                    contacts.Remove(key);
                await ReleasePreviewTouchAsync(contact);
            }
            if (error is not OperationCanceledException)
                _viewModel.AddDiagnosticLog(AppLog.Event("preview_touch_failed", ("error", AppLog.Error(error))));
        }
    }

    private static async Task ReleasePreviewTouchAsync(PreviewTouchContact contact, bool cancelled = true)
    {
        contact.Cancelled |= cancelled;
        if (!contact.Pressed) return;
        contact.Pressed = false;
        contact.MovePending = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await contact.Route.SendAsync("up", contact.X, contact.Y, timeout.Token);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
        catch (System.IO.IOException) { }
    }

    private Task ResetPreviewTouchesAsync(string udid)
    {
        if (!_previewTouches.Remove(udid, out var contacts)) return Task.CompletedTask;
        // Start all releases before yielding; subsequent downs cannot overtake them.
        return Task.WhenAll(contacts.Values.Select(contact => ReleasePreviewTouchAsync(contact)));
    }

    private void ResetAllPreviewTouches()
    {
        foreach (var udid in _previewTouches.Keys.ToArray()) _ = ResetPreviewTouchesAsync(udid);
    }

    private void RetireInvalidPreviewTouches()
    {
        foreach (var contacts in _previewTouches.Values)
            foreach (var pair in contacts.Where(pair => !pair.Value.Route.IsCurrent()).ToArray())
            {
                contacts.Remove(pair.Key);
                _ = ReleasePreviewTouchAsync(pair.Value);
            }
    }
}
