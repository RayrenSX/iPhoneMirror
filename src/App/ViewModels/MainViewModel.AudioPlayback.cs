using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using System.Windows.Threading;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private DispatcherTimer? _previewAudioSaveTimer;

    private void RememberPreviewAudio(DeviceCaptureState state, bool? playAudio = null)
    {
        if (_disposed || System.Windows.Application.Current is not App app) return;
        state.PreferredPlayAudio = playAudio ?? state.PreferredPlayAudio;
        // Make reconnects see the latest value immediately, but coalesce slider writes.
        var preferences = app.UpdateSettings.DeviceVideoPreferences;
        preferences[state.Udid] = preferences.TryGetValue(state.Udid, out var saved)
            ? saved with { PlaybackVolume = state.Volume, PlayAudio = state.PreferredPlayAudio }
            : DeviceVideoPreferences.From(state);
        if (_previewAudioSaveTimer is null)
        {
            _previewAudioSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _previewAudioSaveTimer.Tick += (_, _) => FlushPreviewAudioSettings();
        }
        _previewAudioSaveTimer.Stop();
        _previewAudioSaveTimer.Start();
    }

    private void FlushPreviewAudioSettings()
    {
        if (_previewAudioSaveTimer is not { IsEnabled: true }) return;
        _previewAudioSaveTimer.Stop();
        if (System.Windows.Application.Current is App app && !app.SaveUpdateSettings())
            SetSettingsStatus("SetupSaveFailed");
    }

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
            if (value) StopUsbVolumeMonitor(state.Udid);
            NotifyProjectionAudio();
        }
    }

    private readonly Dictionary<string, UsbVolumeMonitor> _usbVolumeMonitors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usbVolumeUnavailable = new(StringComparer.OrdinalIgnoreCase);

    public bool ShowUsbVolumeButtons => SelectedDevice is { IsWireless: false, IsMediaCast: false } &&
        !SelectedUsesCoreDeviceAudio;
    public bool UsbVolumeUnavailable => SelectedDevice is { } device && _usbVolumeUnavailable.Contains(device.Udid);

    public bool UsbVolumeButtons
    {
        get => ShowUsbVolumeButtons && CurrentDeviceSession?.UsbVolumeButtons == true;
        set
        {
            if (!ShowUsbVolumeButtons || !CanConfigureProjectionAudio || value == UsbVolumeButtons ||
                SelectedDevice is not { } device) return;
            var state = GetOrCreateDeviceState(device);
            state.UsbVolumeButtons = value;
            if (!value) StopUsbVolumeMonitor(state.Udid);
            if (!PersistDeviceVideoPreferences(state) && value) state.UsbVolumeButtons = false;
            OnPropertyChanged();
        }
    }

    private void StopUsbVolumeMonitor(string udid)
    {
        if (_usbVolumeMonitors.Remove(udid, out var monitor)) monitor.Dispose();
        if (_usbVolumeUnavailable.Remove(udid)) OnPropertyChanged(nameof(UsbVolumeUnavailable));
    }

    private void ObserveUsbVolumeButtons(DeviceCaptureState state, NativeCaptureStatus status)
    {
        if (!state.UsbVolumeButtons || _disposed || state.IsStopping || !state.HasSession || state.AudioOnDevice ||
            state.ExternalCapture is not null || DeviceViewModel.IsWirelessUdid(state.Udid) ||
            DeviceViewModel.IsMediaCastUdid(state.Udid) ||
            status.State != CaptureState.Streaming || status.AudioPackets == 0 ||
            state.Handle is not { } handle)
        {
            if (_usbVolumeMonitors.Count != 0) StopUsbVolumeMonitor(state.Udid);
            return;
        }
        if (_usbVolumeMonitors.ContainsKey(state.Udid)) return;
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        UsbVolumeMonitor? monitor = null;
        bool Current() => IsCurrentSession(state, handle) && state.UsbVolumeButtons &&
            !state.AudioOnDevice && state.ExternalCapture is null &&
            _usbVolumeMonitors.TryGetValue(state.Udid, out var active) && ReferenceEquals(active, monitor);
        monitor = new UsbVolumeMonitor(state.Udid, step => dispatcher.InvokeAsync(() =>
        {
            if (!Current()) return;
            var volume = Math.Clamp(state.Volume + step * 6.25, 0, 100);
            if (volume == state.Volume) return;
            var result = InvokeDeviceSetting(() => _core.SetDeviceAudioVolume(handle, volume / 100));
            if (!result.Success) return;
            state.Volume = volume;
            RememberPreviewAudio(state);
            if (!ReferenceEquals(CurrentDeviceSession, state)) return;
            _playbackVolume = volume;
            OnPropertyChanged(nameof(PlaybackVolume));
        }), unavailable => dispatcher.InvokeAsync(() =>
        {
            if (!Current()) return;
            if (unavailable ? _usbVolumeUnavailable.Add(state.Udid) : _usbVolumeUnavailable.Remove(state.Udid))
                OnPropertyChanged(nameof(UsbVolumeUnavailable));
        }));
        _usbVolumeMonitors.Add(state.Udid, monitor);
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
        OnPropertyChanged(nameof(ShowUsbVolumeButtons));
        OnPropertyChanged(nameof(UsbVolumeButtons));
        OnPropertyChanged(nameof(UsbVolumeUnavailable));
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
