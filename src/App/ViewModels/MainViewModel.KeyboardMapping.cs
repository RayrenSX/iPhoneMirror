using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    // The main window owns capture/hook lifetime; the view model only exposes
    // selected-device status and the existing transport's guarded touch route.
    public event Action? KeyboardMappingRequested;
    internal event Action<string?>? MarkersRequested;
    public RelayCommand OpenMarkersCommand => new(() => MarkersRequested?.Invoke(SelectedDevice?.Udid));
    public RelayCommand ManageKeyboardMappingCommand => new(() => KeyboardMappingRequested?.Invoke());
    private string _keyboardMappingStatus = "MappingOff";
    public string KeyboardMappingStatus => Localization.LocalizationService.Get(_keyboardMappingStatus);
    internal void SetKeyboardMappingStatus(string resourceKey)
    {
        if (_keyboardMappingStatus == resourceKey) return;
        _keyboardMappingStatus = resourceKey;
        OnPropertyChanged(nameof(KeyboardMappingStatus));
    }

    private string _keyboardInputModeStatus = "KeyboardInputModeNone";
    public string KeyboardInputModeStatus => Localization.LocalizationService.Get(_keyboardInputModeStatus);
    internal void SetKeyboardInputModeStatus(string resourceKey)
    {
        if (_keyboardInputModeStatus == resourceKey) return;
        _keyboardInputModeStatus = resourceKey;
        OnPropertyChanged(nameof(KeyboardInputModeStatus));
    }

    internal string GetMappingTargetStatus()
    {
        if (_disposed || SelectedDevice is null) return "MappingNoDevice";
        if (SelectedDevice.IsMediaCast && !SelectedDevice.IsWireless) return "MappingUnsupportedDevice";
        if (IsBluetoothControlTarget(SelectedDevice.Udid)) return "MappingBluetoothUnsupported";
        var control = SelectedControl;
        if (control is { Starting: true } or { Stopping: true }) return "MappingConnecting";
        if (GetReadyUsbControlBridge(SelectedDevice.Udid) is null) return "MappingControlNotReady";
        if (!IsCapturing || CurrentSessionHandle == 0 || SourceVideoWidth == 0 || SourceVideoHeight == 0)
            return "MappingGeometryUnavailable";
        return "MappingReady";
    }

    internal MappedTouchRoute? CaptureMappingRoute(Func<bool> isCurrent,
        Func<double, double, (double X, double Y)> transform)
        => CaptureTouchRoute(SelectedDevice?.Udid, isCurrent, transform, requireSelection: true);

    internal bool UsesIndigoTouch(string? targetUdid) => GetReadyUsbControlBridge(targetUdid)?.AuthMode == "indigo";

    internal Func<bool> CaptureNavigationGuard(string? targetUdid)
    {
        var capture = _sessions.Get(targetUdid);
        var revision = capture?.SourceGeometryRevision;
        var preferences = ControlPreferencesFor(targetUdid);
        return () => ReferenceEquals(_sessions.Get(targetUdid), capture) &&
            capture?.SourceGeometryRevision == revision &&
            preferences.HasSameDirection(ControlPreferencesFor(targetUdid));
    }

    internal MappedTouchRoute? CaptureNavigationRoute(string? targetUdid, Func<bool> canSend, bool edgeSwipe = true,
        bool useDuoPanel = false, bool requireOrientation = false, bool automation = false)
    {
        var current = CaptureNavigationGuard(targetUdid);
        var capture = _sessions.Get(targetUdid);
        var geometry = capture?.SourceGeometry ?? default;
        var screen = useDuoPanel && capture?.LastDuoPanelGeometry is { Width: > 0, Height: > 0 } panel
            ? panel : geometry;
        // A new stream can start with a square canvas. Don't guess the bottom edge.
        if ((useDuoPanel || requireOrientation) && BluetoothMouseOrientationMapper.Detect(screen.Width, screen.Height) ==
            BluetoothDeviceOrientation.Unknown) return null;
        var preferences = ControlPreferencesFor(targetUdid);
        // These positions are relative to the phone UI. A desktop preview can
        // be rotated independently and must not change which edge navigates.
        return CaptureTouchRoute(targetUdid,
            () => canSend() && current(),
            (x, y) => BluetoothMouseOrientationMapper.MapNormalized(x, y, screen.Width, screen.Height, 0,
                (BluetoothMouseDirection)preferences.PortraitDirection,
                (BluetoothMouseDirection)preferences.LandscapeDirection,
                preferences.ReverseHorizontal, preferences.ReverseVertical),
            edgeSwipe: edgeSwipe, automation: automation);
    }

    private int _nextTouchPointerId = 1; // The mouse button contact retains ID 1.

    internal MappedTouchRoute? CaptureTouchRoute(string? targetUdid, Func<bool> isCurrent,
        Func<double, double, (double X, double Y)> transform, bool requireSelection = false,
        bool edgeSwipe = false, bool automation = false)
    {
        var route = CaptureTouchBatchRoute(targetUdid, isCurrent, transform, requireSelection, automation);
        if (route is null) return null;
        var pointerId = route.NextPointerId();
        return new(route.Target, route.IsCurrent, (action, x, y, token) =>
            route.SendAsync([new TouchPoint(pointerId, action, x, y) { EdgeSwipe = edgeSwipe }], token), transform);
    }

    private TouchBatchRoute? CaptureTouchBatchRoute(string? targetUdid, Func<bool> isCurrent,
        Func<double, double, (double X, double Y)> transform, bool requireSelection = false, bool automation = false)
    {
        if (targetUdid is null) return null;
        var humanGuard = automation ? (Func<bool>)(() => true) : AutomationHumanGuard(targetUdid);
        if (!humanGuard()) return null;
        var control = FindControl(targetUdid);
        var bridge = GetReadyUsbControlBridge(targetUdid);
        if (control is null || control.Starting || control.Stopping || bridge is null || control.AppleUdid is null ||
            IsBluetoothControlTarget(targetUdid)) return null;
        var appleUdid = control.AppleUdid;
        var mode = control.WiredEnabled && ReferenceEquals(control.WiredBridge, bridge)
            ? ReverseControlMode.Usb : ReverseControlMode.Wireless;
        var routerGeneration = control.Router.Generation;
        var bridgeGeneration = bridge.InputGeneration;
        bool SameSession() => bridge.IsReady && bridge.InputGeneration == bridgeGeneration &&
            control.Router.Owns(appleUdid, mode, routerGeneration);
        bool Current() => humanGuard() && SameSession() && !_disposed &&
            (!requireSelection || DeviceViewModel.UdidEquals(SelectedDevice?.Udid, control.DeviceUdid)) &&
            (ReferenceEquals(control.WiredBridge, bridge) || ReferenceEquals(control.WirelessBridge, bridge)) && isCurrent();
        if (!Current()) return null;
        return new(control.DeviceUdid, Current, () => Interlocked.Increment(ref _nextTouchPointerId), async (points, token) =>
        {
            var releasing = points.All(p => p.Action == "up");
            if (!SameSession()) throw new OperationCanceledException();
            if (!releasing && !Current()) throw new OperationCanceledException();
            // Every gesture keeps its own ID, including cleanup after focus loss.
            // Recheck focus, selection and geometry inside the writer lock;
            // they can change while a down/move waits behind another packet.
            // The transport deliberately exempts cleanup releases from this guard.
            bool CanSend()
            {
                var allowed = Current() && !token.IsCancellationRequested;
                // A dropped API frame cannot be acknowledged as dispatched.
                if (automation && !allowed) throw new OperationCanceledException();
                return allowed;
            }
            await bridge.SendTouchBatchAsync(points, DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(),
                Interlocked.Increment(ref _usbTouchSequence), token, CanSend, bridgeGeneration, requireAllContacts: automation);
            if (!releasing && !Current()) throw new OperationCanceledException();
        }, transform);
    }
}
