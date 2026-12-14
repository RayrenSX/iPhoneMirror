using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private BluetoothObsRelay? _bluetoothObsRelay;
    private DeviceCaptureState? _bluetoothObsDevice;
    private bool _restoreBluetoothObsRoute;
    private bool _bluetoothObsStopping;
    private string _bluetoothObsStatus = "BluetoothObsOff";

    private bool BluetoothObsOwnsAudioRoute => _bluetoothObsRelay is not null || _bluetoothObsStopping;

    public bool CanChangeProjectionAudioRoute => CanSelectDeviceAudio && !BluetoothObsOwnsAudioRoute;

    public bool CanToggleBluetoothObs => !_disposed && !_bluetoothObsStopping &&
        (_bluetoothObsRelay is not null || (CanSelectDeviceAudio && HasCaptureSession));

    public bool BluetoothObsEnabled
    {
        get => _bluetoothObsRelay is not null;
        set
        {
            if (value == BluetoothObsEnabled || !CanToggleBluetoothObs) return;
            if (value) _ = StartBluetoothObsAsync();
            else _ = StopBluetoothObsAsync();
        }
    }

    public string BluetoothObsStatus => LocalizationService.Get(_bluetoothObsStatus != "BluetoothObsOff"
        ? _bluetoothObsStatus
        : SelectedDevice is null or { IsWireless: true } or { IsMediaCast: true } or { IsPairedNetwork: true } || !HasCaptureSession
            ? "BluetoothObsOff"
            : !CanToggleBluetoothObs ? "BluetoothObsUnavailable" : "BluetoothObsAvailable");
    public string BluetoothObsInput => BluetoothObsRelay.Input;
    public bool ShowBluetoothObsInput => _bluetoothObsStatus == "BluetoothObsReady";

    private async Task StartBluetoothObsAsync()
    {
        if (!CanToggleBluetoothObs || SelectedDevice is not { } device || CurrentDeviceSession is not { } state)
            return;

        var restoreRoute = !state.AudioOnDevice;
        if (restoreRoute)
        {
            ProjectionAudioOnDevice = true;
            if (!state.AudioOnDevice)
            {
                UpdateBluetoothObsStatus("BluetoothObsRouteFailed");
                return;
            }
        }

        var relay = new BluetoothObsRelay();
        _bluetoothObsDevice = state;
        _restoreBluetoothObsRoute = restoreRoute;
        _bluetoothObsRelay = relay;
        UpdateBluetoothObsStatus("BluetoothObsStarting");
        relay.Start(device.Name);
        try
        {
            await relay.Ready;
            if (!ReferenceEquals(_bluetoothObsRelay, relay)) return;
            UpdateBluetoothObsStatus("BluetoothObsReady");
            await relay.Completion;
            if (ReferenceEquals(_bluetoothObsRelay, relay))
                await StopBluetoothObsAsync("BluetoothObsConnectFailed");
        }
        catch (Exception error)
        {
            if (!ReferenceEquals(_bluetoothObsRelay, relay)) return;
            DiagnosticLogger.Exception("bluetooth_obs", "relay_failed", error);
            await StopBluetoothObsAsync(error is BluetoothObsException expected
                ? expected.ResourceKey
                : "BluetoothObsCaptureFailed");
        }
    }

    private async Task StopBluetoothObsAsync(string status = "BluetoothObsOff")
    {
        if (_bluetoothObsRelay is not { } relay) return;
        var device = _bluetoothObsDevice;
        var restoreRoute = _restoreBluetoothObsRoute;
        _bluetoothObsRelay = null;
        _bluetoothObsDevice = null;
        _restoreBluetoothObsRoute = false;
        _bluetoothObsStopping = true;
        UpdateBluetoothObsStatus("BluetoothObsStopping");
        try
        {
            await relay.DisposeAsync();
            if (restoreRoute && device is not null && device.AudioOnDevice)
            {
                if (_disposed || !device.HasSession ||
                    ApplyProjectionAudio(device, (uint)device.AudioBuffer, device.SyncAudioPreview, deviceOutput: false))
                    device.AudioOnDevice = false;
            }
        }
        finally
        {
            _bluetoothObsStopping = false;
            UpdateBluetoothObsStatus(status);
            NotifyProjectionAudio();
        }
    }

    private void UpdateBluetoothObsStatus(string status)
    {
        _bluetoothObsStatus = status;
        NotifyBluetoothObsProperties();
    }

    private void NotifyBluetoothObsProperties()
    {
        OnPropertyChanged(nameof(CanChangeProjectionAudioRoute));
        OnPropertyChanged(nameof(ProjectionAudioRouteHint));
        OnPropertyChanged(nameof(ProjectionAudioRouteHintRequiresAction));
        OnPropertyChanged(nameof(CanToggleBluetoothObs));
        OnPropertyChanged(nameof(BluetoothObsEnabled));
        OnPropertyChanged(nameof(BluetoothObsStatus));
        OnPropertyChanged(nameof(ShowBluetoothObsInput));
    }

    private void UpdateBluetoothObsTarget()
    {
        if (_bluetoothObsDevice is { } state &&
            (!ReferenceEquals(CurrentDeviceSession, state) || !state.HasSession))
            _ = StopBluetoothObsAsync();
        NotifyBluetoothObsProperties();
    }
}
