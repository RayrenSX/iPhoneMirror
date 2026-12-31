using System.Windows;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;
using L = IPhoneMirror.App.Localization.LocalizationService;
using Mode = IPhoneMirror.App.Services.ReverseControlMode;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private sealed class ControlRequest(Mode mode)
    {
        internal Mode Mode = mode;
        internal bool Cancelled;
        internal bool Confirmed;
        internal bool StopFallback;
        internal readonly CancellationTokenSource Cancellation = new();
    }

    private string? _connectingBluetoothDevice;
    private readonly Dictionary<string, ControlRequest> _controlRequests = new(StringComparer.OrdinalIgnoreCase);
    internal static Mode[] ControlOrder(Mode first, bool fallback, bool reverse)
    {
        if (first is not (Mode.Usb or Mode.Wireless or Mode.Bluetooth)) return [];
        if (!fallback) return [first];
        var order = new[] { Mode.Usb, Mode.Wireless, Mode.Bluetooth }.Where(m => m != first).ToArray();
        return reverse ? [first, order[1], order[0]] : [first, order[0], order[1]];
    }

    private static string TransportLabel(Mode mode) => L.Get(mode switch
    {
        Mode.Usb => "ReverseControlTransportWired",
        Mode.Wireless => "ReverseControlTransportWireless",
        _ => "ReverseControlTransportBluetooth"
    });

    private static ControlStatusMode StatusMode(Mode mode) => mode switch
    {
        Mode.Bluetooth => ControlStatusMode.Bluetooth,
        Mode.Wireless => ControlStatusMode.Wireless,
        _ => ControlStatusMode.Usb
    };

    private Mode ActiveMethod(string id) => IsBluetoothControlTarget(id) ? Mode.Bluetooth :
        FindControl(id) is { WirelessEnabled: true } ? Mode.Wireless :
        FindControl(id) is { WiredEnabled: true } ? Mode.Usb : Mode.None;

    public bool CanToggleControl => CanToggleControlFor(SelectedDevice?.Udid);
    public string ControlButtonText => ControlCaption(SelectedDevice?.Udid);
    public string ControlButtonStatus => SelectedDevice is not { } device ? L.Get("MirroringActionStartFirst") :
        ProjectionManagesWirelessControl(device.Udid) ? L.Get("CoreDeviceMirrorStopFirst") :
        IsBluetoothControlTarget(device.Udid) ? BluetoothControlStatus :
        FindControl(device.Udid) is { } session && (session.Enabled || session.Starting || session.Failed)
            ? L.RefreshText(session.Status) : CanToggleControl ? ControlButtonText : L.Get("MirroringActionStartFirst");

    internal string ControlCaption(string? id)
    {
        if (id == null) return L.Get("ControlTurnOn");
        if (ProjectionManagesWirelessControl(id)) return L.Get("ReverseControlWirelessEnabled");
        if (_controlRequests.TryGetValue(id, out var request))
            return request.Cancelled ? L.Get("ControlStageStopping") : L.Format("ControlCancelMethod", TransportLabel(request.Mode));
        if (FindControl(id) is { Stopping: true }) return L.Get("ControlStageStopping");
        if (FindControl(id) is { Starting: true }) return L.Get("UsbControlStarting");
        var mode = ActiveMethod(id);
        if (mode == Mode.Bluetooth && !BluetoothControlIsConnected) return L.Get("ControlBluetoothWaitingCancel");
        return mode == Mode.None ? L.Get("ControlTurnOn") : L.Format("ControlTurnOffMethod", TransportLabel(mode));
    }

    private void NotifyUnifiedControl()
    {
        OnPropertyChanged(nameof(CanToggleControl));
        OnPropertyChanged(nameof(ControlButtonText));
        OnPropertyChanged(nameof(ControlButtonStatus));
    }

    internal bool CanToggleControlFor(string? id)
    {
        if (_disposed || id == null || ProjectionManagesWirelessControl(id)) return false;
        if (_controlRequests.TryGetValue(id, out var request)) return !request.Cancelled;
        if (FindControl(id) is { Starting: true } or { Stopping: true }) return false;
        if (HasActiveMirroringControl(id)) return !_bluetoothControlStopping;
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, id));
        if (!IsControlDeviceAvailable(device) || SetupActive || !AutomationHumanAllowed(id)) return false;
        var state = _sessions.Get(id);
        var first = ResolveMirroringControlMode(DefaultControlMethod.Mode, id);
        return ControlOrder(first, ControlFallback, false).Any(mode => mode switch
        {
            Mode.Usb => CanToggleMirroringControl(id, false),
            Mode.Wireless => CanToggleMirroringControl(id, true),
            _ => IsMirroringVideoAvailable(state) && _connectingBluetoothDevice == null && CanEnableBluetoothControlFor(id)
        });
    }

    private void BlockFallback(string id)
    {
        if (_controlRequests.TryGetValue(id, out var request)) request.StopFallback = true;
    }

    private void CheckControlFailure(string id, Exception error, string? code)
    {
        // A permission or identity decision is not a transport outage.
        if (error is ControlBindingException or BridgeUserActionRequiredException or OperationCanceledException ||
            code is "apple_device_not_trusted" or "apple_device_locked" or "device_identity_mismatch" or
                "developer_mode_required" or "developer_mode_reveal_failed" or "developer_mode_reveal_timeout" or
                "wireless_remote_pairing_required" or "developer_image_download_integrity_failed")
            BlockFallback(id);
    }

    private void UserStoppedControl(string? id)
    {
        if (id == null) return;
        if (_sessions.Get(id) is { HasSession: true } state)
        {
            state.ControlRequestVersion++;
            state.AutoControlAttempted = true;
        }
        if (_controlRequests.TryGetValue(id, out var request))
        {
            request.Cancelled = true;
            request.Cancellation.Cancel();
        }
        NotifyUnifiedControl();
    }

    internal async Task ToggleControlAsync(string id, Action<ControlStatusMode>? present = null)
    {
        if (!CanToggleControlFor(id)) return;
        var current = _controlRequests.TryGetValue(id, out var pending) ? pending.Mode : ActiveMethod(id);
        if (current != Mode.None)
        {
            var status = GetControlStatus(StatusMode(current), id);
            var prior = status.Current;
            await CancelReverseControlAsync(StatusMode(current), id);
            if (status.Current?.Stage != ControlStage.Failed || ReferenceEquals(status.Current, prior))
                ReverseControlStatusWindow.CloseForService(status);
            return;
        }
        if (_sessions.Get(id) is not { HasSession: true } state) return;
        state.AutoControlAttempted = true;
        state.ControlRequestVersion++;
        await ConnectPreferredAsync(state, ResolveMirroringControlMode(DefaultControlMethod.Mode, id), false, present);
    }

    // Only try transports bound to this exact mirror. If none are bound,
    // start the preferred one once so its existing binding guidance is shown.
    private Mode[] AvailableMethods(DeviceViewModel device, Mode first, bool automatic)
    {
        var id = device.Udid;
        var order = ControlOrder(first, ControlFallback, ControlSettings?.ReverseBackupOrder == true);
        var video = automatic || IsMirroringVideoAvailable(_sessions.Get(id));
        var available = order.Where(mode => mode switch
        {
            Mode.Usb => (video || HasWiredControlSource(device, _sessions.Get(id))) && CanEnableUsbControlFor(device),
            Mode.Wireless => video && CanEnableWirelessControlFor(device),
            _ => video && _connectingBluetoothDevice == null && CanEnableBluetoothControlFor(id)
        }).ToArray();
        var bound = available.Where(mode => _identityResolver.ResolveControlBinding(device, mode) != null).ToArray();
        if (bound.Length == 0) return available.Take(1).ToArray();
        if (device.IsWireless && bound.Length > 1 && bound.Contains(Mode.Usb))
        {
            var apple = _identityResolver.Resolve(device).AppleUdid;
            if (!Devices.Any(d => IsUsbMirroringDevice(d) && IsControlDeviceAvailable(d) &&
                AppleDeviceIdentity.Matches(d.Udid, apple)))
                return bound.Where(m => m != Mode.Usb).ToArray();
        }
        return bound;
    }

    // Advertising alone does not establish a connection. With backups configured,
    // give a bound phone time to subscribe, then release the old HID session first.
    private async Task WaitForBluetoothBackupAsync(string id, string name, ControlRequest request, Func<bool> current)
    {
        var session = _bluetoothControlInputSession;
        var until = Environment.TickCount64 + 30000;
        while (IsBluetoothControlTarget(id) && session == _bluetoothControlInputSession &&
            !_bluetoothControlCalibrated && ControlStatus.Current?.Stage != ControlStage.Failed)
        {
            if (!current() || !ControlFallback || ControlStatus.Current?.Prompt != null) return;
            if (Environment.TickCount64 >= until) break;
            await Task.Delay(200, request.Cancellation.Token);
        }
        if (!current() || _bluetoothControlCalibrated || session != _bluetoothControlInputSession ||
            !IsBluetoothControlTarget(id) || !ControlFallback) return;
        await DisableBluetoothControlAsync();
        if (current() && !_bluetoothControlEnabled && !_bluetoothControlStarting)
            ControlStatus.Failed(ControlStatusMode.Bluetooth, name, L.Get("ControlBluetoothStartFailed"));
    }

    // Test fixtures substitute only the physical connection, leaving selection,
    // cancellation, ownership checks and the status flow in production code.
    internal Func<string, Mode, Task>? ControlConnector { get; set; }

    private async Task ConnectPreferredAsync(DeviceCaptureState state, Mode first, bool automatic,
        Action<ControlStatusMode>? present = null)
    {
        var id = state.Udid;
        var handle = state.Handle;
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, id));
        if (handle == null || !IsCurrentSession(state, handle) || !IsControlDeviceAvailable(device) ||
            ProjectionManagesWirelessControl(id) || HasActiveMirroringControl(id) || IsDeviceControlBusy(id) ||
            SetupActive || !AutomationHumanAllowed(id) || _controlRequests.ContainsKey(id)) return;
        var order = AvailableMethods(device!, first, automatic);
        if (order.Length == 0)
        {
            if (automatic && first == Mode.Bluetooth && (IsBusy || _connectingBluetoothDevice != null)) state.AutoControlAttempted = false;
            return;
        }
        var generation = _mirroringControlPreferenceGeneration;
        var version = state.ControlRequestVersion;
        var request = new ControlRequest(order[0]);
        _controlRequests.Add(id, request);
        if (automatic) _mirroringControlStartup.Add(id);
        ControlStatusService? previous = null;
        bool Current() => !request.Cancelled && version == state.ControlRequestVersion &&
            IsCurrentSession(state, handle) && IsControlDeviceAvailable(device) &&
            !ProjectionManagesWirelessControl(id) && !SetupActive && AutomationHumanAllowed(id) &&
            (!automatic || state.AutoControlStreaming && generation == _mirroringControlPreferenceGeneration);
        try
        {
            var bindings = order.Select(mode => _identityResolver.ResolveControlBinding(device, mode)).ToArray();
            for (int i = 0; i < order.Length; i++)
            {
                var mode = order[i];
                if (!Current() || HasActiveMirroringControl(id) || IsDeviceControlBusy(id)) return;
                if (i > 0)
                {
                    if (!ControlFallback || request.StopFallback ||
                        bindings[i]?.Matches(_identityResolver.ResolveControlBinding(device, mode)) != true) break;
                    if (!AvailableMethods(device!, first, automatic).Contains(mode)) continue;
                }
                request.Mode = mode;
                var kind = StatusMode(mode);
                var status = GetControlStatus(kind, id);
                if (previous != null && previous != status) ReverseControlStatusWindow.CloseForService(previous);
                previous = status;
                NotifyUnifiedControl();
                status.DeferFailure = i + 1 < order.Length;
                try
                {
                    if (!automatic) present?.Invoke(kind);
                    if (!Current()) return;
                    AddDiagnosticLog(AppLog.Event("control_route_attempt", ("device", AppLog.Device(id)),
                        ("mode", mode), ("automatic", automatic), ("attempt", i + 1)));
                    if (ControlConnector != null) await ControlConnector(id, mode);
                    else if (mode == Mode.Bluetooth)
                    {
                        if (_connectingBluetoothDevice != null || _bluetoothControlEnabled) continue;
                        _connectingBluetoothDevice = id;
                        try
                        {
                            await EnableBluetoothControlAsync(id, cancellationToken: request.Cancellation.Token);
                            if (i + 1 < order.Length && IsBluetoothControlTarget(id))
                                await WaitForBluetoothBackupAsync(id, device!.Name, request, Current);
                        }
                        finally { _connectingBluetoothDevice = null; }
                    }
                    else await StartDeviceControlAsync(id, mode == Mode.Wireless);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error)
                {
                    CheckControlFailure(id, error, null);
                    DiagnosticLogger.Exception("control", "control_route_failed", error);
                    status.Failed(kind, device!.Name, L.Get("ControlOperationFailed"), error.Message);
                }
                finally { status.DeferFailure = false; }
                if (!Current() || HasActiveMirroringControl(id) || status.Current?.Stage != ControlStage.Failed) return;
                if (request.StopFallback || FindControl(id) is { WiredBridge: not null } or { WirelessBridge: not null }) break;
            }
            if (Current() && previous is { Current.Stage: ControlStage.Failed } && Application.Current?.MainWindow is { } owner)
                ReverseControlStatusWindow.Show(owner, previous, retry: () =>
                {
                    if (!IsCurrentSession(state, handle) || HasActiveMirroringControl(id)) return;
                    ReverseControlStatusWindow.CloseForService(previous);
                    _ = ToggleControlAsync(id, present);
                });
        }
        finally
        {
            if (automatic) _mirroringControlStartup.Remove(id);
            _controlRequests.Remove(id);
            request.Cancellation.Dispose();
            NotifyUnifiedControl();
        }
    }
}
