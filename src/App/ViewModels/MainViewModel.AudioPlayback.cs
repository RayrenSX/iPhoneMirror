using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    public bool CanConfigureProjectionAudio => SelectedDevice is { IsMediaCast: false } &&
        CurrentDeviceSession is not ({ IsStarting: true } or { IsStopping: true });

    private bool SelectedUsesCoreDeviceAudio => SelectedDevice is { } device &&
        (device.IsPairedNetwork || UsesCoreDeviceProjection(device.Udid));

    public bool CanSelectDeviceAudio => CanConfigureProjectionAudio && !SelectedUsesCoreDeviceAudio &&
        SelectedDevice is { IsWireless: false } && !IsMediaOutputRunning && !IsMediaOutputTransitioning;

    public bool ShowWindowsAudioControls => !ProjectionAudioOnDevice;

    private readonly UsbAudioFlow _usbAudioFlow = new(TimeProvider.System);

    private bool UsbAudioInterrupted => !ProjectionAudioOnDevice && !BluetoothObsOwnsAudioRoute &&
        CurrentDeviceSession is { Handle: { } handle } && _usbAudioFlow.Interrupted(handle);

    private void ObserveUsbAudioFlow(DeviceCaptureState state, NativeCaptureStatus status)
    {
        var before = UsbAudioInterrupted;
        _usbAudioFlow.Observe(state.ExternalCapture is null && !DeviceViewModel.IsWirelessUdid(state.Udid) &&
            !state.AudioOnDevice && !BluetoothObsOwnsAudioRoute ? state.Handle : null, status);
        if (before == UsbAudioInterrupted) return;
        OnPropertyChanged(nameof(ProjectionAudioRouteHint));
        OnPropertyChanged(nameof(ProjectionAudioRouteHintRequiresAction));
    }

    private string ProjectionAudioRouteHintKey =>
        SelectedDevice is null ? "StatusWaitingDevice" :
        BluetoothObsOwnsAudioRoute ? "BluetoothObsRouteLocked" :
        SelectedUsesCoreDeviceAudio ? "ProjectionAudioWindowsHint" :
        IsWirelessSelected || IsMediaCastSelected ? "ProjectionAudioAirPlayHint" :
        UsbAudioInterrupted ? "ProjectionUsbAudioInterrupted" :
        !CanSelectDeviceAudio ? "ProjectionAudioBusyHint" :
        ProjectionAudioOnDevice ? "ProjectionAudioDeviceHint" : "ProjectionAudioWindowsHint";

    public string ProjectionAudioRouteHint => LocalizationService.Get(ProjectionAudioRouteHintKey);

    public bool ProjectionAudioRouteHintRequiresAction =>
        !CanChangeProjectionAudioRoute || UsbAudioInterrupted;

    public int ProjectionAudioRouteIndex
    {
        get => ProjectionAudioOnDevice ? 1 : 0;
        set
        {
            if ((value is 0 or 1) && CanChangeProjectionAudioRoute) ProjectionAudioOnDevice = value == 1;
        }
    }

    private bool ProjectionAudioOnDevice
    {
        get => !IsMediaCastSelected && !SelectedUsesCoreDeviceAudio && CurrentDeviceSession?.AudioOnDevice == true;
        set
        {
            if (value == ProjectionAudioOnDevice || !CanConfigureProjectionAudio ||
                (value && !CanSelectDeviceAudio)) return;
            if (SelectedDevice is not { } device) return;
            var state = GetOrCreateDeviceState(device);
            if (!ApplyProjectionAudio(state, (uint)state.AudioBuffer, state.SyncAudioPreview, value)) return;
            state.AudioOnDevice = value;
            NotifyProjectionAudio();
            SetSettingsStatus(value ? "ProjectionAudioDeviceRequested" : "ProjectionAudioWindowsRequested");
        }
    }

    public bool ProjectionAudioSync
    {
        get => !IsMediaCastSelected && CurrentDeviceSession?.SyncAudioPreview == true;
        set
        {
            if (!CanConfigureProjectionAudio || value == ProjectionAudioSync || SelectedDevice is not { } device) return;
            var state = GetOrCreateDeviceState(device);
            if (!ApplyProjectionAudio(state, (uint)state.AudioBuffer, value, ProjectionAudioOnDevice)) return;
            state.SyncAudioPreview = value;
            SaveProjectionAudioTiming(state);
            NotifyProjectionAudio();
        }
    }

    public int ProjectionAudioBufferIndex
    {
        get => (int)(CurrentDeviceSession?.AudioBuffer ?? ProjectionAudioBuffer.Default);
        set
        {
            if (value < 0 || value > 3 || !CanConfigureProjectionAudio ||
                value == ProjectionAudioBufferIndex || SelectedDevice is not { } device) return;
            var state = GetOrCreateDeviceState(device);
            if (!ApplyProjectionAudio(state, (uint)value, state.SyncAudioPreview, ProjectionAudioOnDevice)) return;
            state.AudioBuffer = (ProjectionAudioBuffer)value;
            SaveProjectionAudioTiming(state);
            NotifyProjectionAudio();
        }
    }

    private void SaveProjectionAudioTiming(DeviceCaptureState state)
    {
        if (System.Windows.Application.Current is App) PersistDeviceVideoPreferences(state);
    }

    private bool ApplyProjectionAudio(DeviceCaptureState state, uint buffer, bool sync, bool deviceOutput)
    {
        if (!state.HasSession) return true;
        var result = InvokeDeviceSetting(() => _core.SetDeviceAudioPlaybackPreferences(state.Handle!, buffer, sync, deviceOutput));
        if (!result.Success)
        {
            SetRawSettingsStatus(result.Message);
            NotifyProjectionAudio();
        }
        return result.Success;
    }

    private void NotifyProjectionAudio()
    {
        UpdateBluetoothObsTarget();
        OnPropertyChanged(nameof(CanConfigureProjectionAudio));
        OnPropertyChanged(nameof(CanSelectDeviceAudio));
        OnPropertyChanged(nameof(ShowWindowsAudioControls));
        OnPropertyChanged(nameof(ProjectionAudioRouteIndex));
        OnPropertyChanged(nameof(ProjectionAudioSync));
        OnPropertyChanged(nameof(ProjectionAudioBufferIndex));
    }
}

// Observe transport progress, not PCM amplitude. Silence is valid audio.
// A stalled phone audio route must never trigger a USB restart or take
// over a microphone midway through a recording.
internal sealed class UsbAudioFlow(TimeProvider clock)
{
    private NativeSessionHandle? _session;
    private ulong _audio;
    private ulong _video;
    private long _lastProgress;
    private bool _interrupted;

    internal bool Interrupted(NativeSessionHandle session) =>
        _interrupted && ReferenceEquals(session, _session);

    internal void Observe(NativeSessionHandle? session, NativeCaptureStatus status)
    {
        if (session is null || status.State != CaptureState.Streaming || status.AudioPackets == 0 ||
            !ReferenceEquals(session, _session) || _audio != status.AudioPackets ||
            status.VideoFrames < _video)
        {
            _session = session;
            _audio = status.AudioPackets;
            _video = status.VideoFrames;
            _lastProgress = clock.GetTimestamp();
            _interrupted = false;
            return;
        }
        if (status.VideoFrames > _video &&
            clock.GetElapsedTime(_lastProgress) >= TimeSpan.FromSeconds(4))
            _interrupted = true;
    }
}
