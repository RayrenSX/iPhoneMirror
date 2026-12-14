using System.Windows;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel : IAutomationBackend
{
    internal DeviceInputService DeviceInput { get; } = new();
    internal AutomationOwnership AutomationOwnership { get; } = new();
    internal Func<string, bool>? AutomationHumanInputBusy { get; set; }
    internal void ConfigureAutomationInputAdmission() => _bluetoothControl.InputAdmission = () =>
        AutomationOwnership.EnterInput(AutomationPhysicalId(_bluetoothControlDeviceUdid ?? ""));
    internal bool AutomationBluetoothBusy(string physical) =>
        _bluetoothControlDeviceUdid is { } source && AutomationPhysicalId(source) == physical && _bluetoothControl.HasPendingInput;

    private Task<T> AutomationUiAsync<T>(Func<T> read, CancellationToken cancellation,
        DispatcherPriority priority = DispatcherPriority.Normal) =>
        Application.Current.Dispatcher.InvokeAsync(read, priority, cancellation).Task;

    internal string AutomationPhysicalId(string source)
    {
        var profile = _reverseBindings.FindByIdentity(DeviceViewModel.IsWirelessUdid(source)
            ? DeviceIdentityType.AirPlay : DeviceIdentityType.Wired, source);
        return profile is null ? source : profile.Id.ToString("N");
    }

    internal bool AutomationHumanAllowed(string? source) => source is not null &&
        AutomationOwnership.HumanAllowed(AutomationPhysicalId(source));
    internal Func<bool> AutomationHumanGuard(string source) =>
        AutomationOwnership.CaptureHumanGuard(AutomationPhysicalId(source));

    async Task<IReadOnlyList<AutomationDevice>> IAutomationBackend.GetDevicesAsync(CancellationToken cancellation)
    {
        var ids = await AutomationUiAsync(() => Devices.Where(d => !d.IsMediaCast || d.IsWireless)
            .Select(d => AutomationDeviceId.Encode(d.Udid)).ToArray(), cancellation);
        var devices = new List<AutomationDevice>();
        foreach (var id in ids)
        {
            try { devices.Add((await ((IAutomationBackend)this).ResolveAsync(id, cancellation)).Device); }
            catch (AutomationException e) when (e.Code == "DEVICE_NOT_FOUND") { }
        }
        return devices;
    }

    async Task<AutomationTarget> IAutomationBackend.ResolveAsync(string id, CancellationToken cancellation)
    {
        var capture = await AutomationUiAsync(() =>
        {
            var device = FindAutomationDevice(id);
            var state = _sessions.Get(device.Udid);
            return (Device: device, State: state, Handle: state?.Handle);
        }, cancellation);
        NativeCaptureStatus? status = null;
        (uint Width, uint Height) frameSize = default;
        if (capture.State?.IsStopping != true && capture.Handle is { IsClosed: false, IsInvalid: false } handle)
        {
            try
            {
                (status, frameSize) = await Task.Run(() =>
                    (_core.GetDeviceSessionStatus(handle), _core.GetDeviceFrameSize(handle) ?? default), cancellation);
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { }
        }
        return await AutomationUiAsync(() =>
        {
            var device = capture.Device;
            if (!Devices.Contains(device)) throw new AutomationException("DEVICE_NOT_FOUND", "Device was not found.", 404);
            var profile = _identityResolver.ResolveProfile(device).Profile;
            var physical = profile?.Id.ToString("N") ?? device.Udid;
            var keyboard = CaptureDirectKeyboardRoute(device.Udid, automation: true, includeTouchOnly: true);
            var control = FindControl(device.Udid);
            var bridge = GetReadyUsbControlBridge(device.Udid);
            var native = capture.Handle;
            var sameCapture = capture.State?.IsStopping != true && ReferenceEquals(_sessions.Get(device.Udid)?.Handle, native);
            var (width, height) = sameCapture ? frameSize : default;
            var preferences = ControlPreferencesFor(device.Udid);
            var portrait = (BluetoothMouseDirection)preferences.PortraitDirection;
            var landscape = (BluetoothMouseDirection)preferences.LandscapeDirection;
            var reverseX = preferences.ReverseHorizontal;
            var reverseY = preferences.ReverseVertical;
            var generation = control?.Router.Generation ?? keyboard?.Generation ?? 0;
            var geometry = CreateAutomationGeometry(native?.RawHandle ?? 0, width, height, preferences);
            var binding = _identityResolver.ResolveControlBinding(device,
                bridge is not null ? (control?.WiredEnabled == true ? ReverseControlMode.Usb : ReverseControlMode.Wireless) : ReverseControlMode.Bluetooth);
            bool? CheckCurrent()
            {
                if (_disposed || keyboard?.IsCurrent() != true || capture.State?.IsStopping == true ||
                    !ReferenceEquals(_sessions.Get(device.Udid)?.Handle, native) ||
                    !preferences.HasSameDirection(ControlPreferencesFor(device.Udid)) ||
                    (control is not null && control.Router.Generation != generation) ||
                    binding?.Matches(_identityResolver.ResolveControlBinding(device,
                        bridge is not null ? (control?.WiredEnabled == true ? ReverseControlMode.Usb : ReverseControlMode.Wireless) : ReverseControlMode.Bluetooth)) != true)
                    return false;
                if (native is null) return true;
                if (native.IsClosed || native.IsInvalid) return false;
                return _core.GetDeviceFrameSize(native) is { } size ? size == (width, height) : null;
            }
            bool Current() => CheckCurrent() == true;
            var touching = bridge is not null && width > 0 && height > 0 && binding is not null;
            var clipboard = bridge?.SupportsAutomationClipboard == true && binding is not null && keyboard is not null;
            var keyboardAvailable = keyboard is not null && bridge?.SupportsPhysicalKeyboard != false;
            var online = device.State != ConnectionState.Disconnected;
            var capturing = sameCapture && native is { IsClosed: false, IsInvalid: false } &&
                status?.State is CaptureState.Streaming;
            var dto = new AutomationDevice(id, device.Name, device.ProductType, device.OsVersion,
                device.AutomationConnection, online, keyboard is not null && binding is not null,
                profile?.Id, keyboard?.Transport, capturing, geometry,
                new(touching, touching, touching, touching, touching, touching, keyboardAvailable,
                    clipboard && keyboard?.PasteTextAsync is not null, clipboard, clipboard,
                    capturing && width > 0 && height > 0 && status?.IsVideoFramePending != true));
            // Capture the route on its owner thread. Workers use only the guarded
            // delegates, never enumerate WPF collections to choose a target.
            Func<bool>? admitted = null;
            var route = CaptureTouchRoute(device.Udid, () => Current() && admitted?.Invoke() != false,
                (x, y) => BluetoothMouseOrientationMapper.MapNormalized(x, y, width, height, 0,
                    portrait, landscape, reverseX, reverseY), automation: true);
            return new AutomationTarget(dto, device.Udid, physical, CheckCurrent,
                p => BluetoothMouseOrientationMapper.MapNormalized(p.X, p.Y, width, height, 0,
                    portrait, landscape, reverseX, reverseY),
                guard => { admitted = guard; return route; }, keyboard,
                bridge is null || !clipboard ? null : (kind, text, token) =>
                    bridge.AutomationClipboardAsync(kind, text, Current, token)) {
                    SessionCurrent = () => keyboard?.IsCurrent() == true,
                    DeviceHub = bridge?.SupportsDeviceHub == true ?
                        (action, args, guard, ct) => bridge.DeviceHubAsync(action, args, guard, ct) : null,
                    HardwareBusy = () => bridge?.InputWritePending == true ||
                    (keyboard is not null && DeviceInput.KeyboardGate(keyboard).CurrentCount == 0) ||
                    (bridge is null && _bluetoothControl.HasPendingInput) };
        }, cancellation);
    }

    private DeviceViewModel FindAutomationDevice(string id) =>
        Devices.FirstOrDefault(d => (!d.IsMediaCast || d.IsWireless) && AutomationDeviceId.Encode(d.Udid) == id)
        ?? throw new AutomationException("DEVICE_NOT_FOUND", "Device was not found.", 404);

    private static AutomationGeometry CreateAutomationGeometry(ulong handle, uint width, uint height,
        DeviceControlPreferences preferences) => new(width, height,
        $"{handle:x}:{width}:{height}:{preferences.PortraitDirection}:{preferences.LandscapeDirection}:{preferences.ReverseHorizontal}:{preferences.ReverseVertical}");

    Task<AutomationScreenshotTarget> IAutomationBackend.ResolveScreenshotAsync(string id, CancellationToken cancellation) =>
        AutomationUiAsync(() =>
        {
            var device = FindAutomationDevice(id);
            var source = device.Udid;
            var state = _sessions.Get(source);
            var handle = state?.Handle;
            var handleId = handle?.RawHandle ?? 0;
            var preferences = ControlPreferencesFor(source);
            bool Current() => !_disposed && handle is { IsClosed: false, IsInvalid: false } &&
                state?.IsStopping != true &&
                ReferenceEquals(_sessions.Get(source)?.Handle, handle);
            AutomationGeometry? GetCurrentGeometry(VideoFrame frame)
            {
                if (!Current()) return null;
                var status = _core.GetDeviceSessionStatus(handle!);
                if (!Current() || status.State != CaptureState.Streaming || status.IsVideoFramePending ||
                    _core.GetDeviceFrameSize(handle!) != (frame.Width, frame.Height) ||
                    state?.VideoProtected == true || !preferences.HasSameDirection(ControlPreferencesFor(source)))
                    return null;
                return CreateAutomationGeometry(handleId, frame.Width, frame.Height, preferences);
            }
            return new AutomationScreenshotTarget(source, device.State != ConnectionState.Disconnected, handle,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(state?.VideoProtected == true ? null : ReadDeviceScreenshot(source, handle));
                }, Current, GetCurrentGeometry);
        }, cancellation, DispatcherPriority.Background);

    Task<bool> IAutomationBackend.IsHumanInputBusyAsync(string physicalId, CancellationToken cancellation) =>
        AutomationUiAsync(() => AutomationHumanInputBusy?.Invoke(physicalId) != false, cancellation);

    async Task IAutomationBackend.ReserveAsync(string physicalId, Action reserve, CancellationToken cancellation) =>
        await AutomationUiAsync(() =>
        {
            if (AutomationHumanInputBusy?.Invoke(physicalId) != false)
                throw new AutomationException("CONTROL_LOCKED", "Wait until manual input has finished.");
            reserve();
            return true;
        }, cancellation);
}
