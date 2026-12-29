using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal Services.Automation.CaptureEvents CaptureEvents { get; } = new();

    private void ObserveCaptureSession(DeviceCaptureState state, NativeCaptureStatus status)
    {
        ObserveUsbVolumeButtons(state, status);
        if (state.IsStopping || !state.HasSession || DeviceViewModel.IsMediaCastUdid(state.Udid)) return;
        // Match the API's capturing flag, independent of preview size and foreground selection.
        CaptureEvents.SetStreaming(state.Udid, status.State == CaptureState.Streaming);
    }

    public bool HasMirroringVideo => IsMirroringVideoAvailable(CurrentDeviceSession);
    public string ProjectionPictureActionText => LocalizationService.Get(
        HasMirroringVideo ? "IndependentWindowImageSettings" : "MirroringActionStartFirst");

    private bool _canReturnToMainPreview;
    public string PreviewWindowActionText => LocalizationService.Get(
        _canReturnToMainPreview ? "ReturnToMainPreview" : "SeparateWindow");
    public bool CanTogglePreviewWindow => _canReturnToMainPreview || CanUseVisualPreviewTools;

    internal void SetCanReturnToMainPreview(bool available)
    {
        if (Set(ref _canReturnToMainPreview, available, nameof(PreviewWindowActionText)))
            OnPropertyChanged(nameof(CanTogglePreviewWindow));
    }

    private static bool IsMirroringVideoAvailable(DeviceCaptureState? state) =>
        IsSessionPresentable(state) && state is { HasMirroringVideo: true, VideoProtected: false };

    // Only the explicit wired toggle can start during first-frame wait. Audio
    // establishes that the USB stream is live, but provides no preview geometry.
    private static bool HasWiredControlSource(DeviceViewModel? device, DeviceCaptureState? state) =>
        IsMirroringVideoAvailable(state) ||
        (IsSessionPresentable(state) && state is { ExternalCapture: null, VideoProtected: false,
            HasAudioBeforeFirstFrame: true } && device is not null && IsUsbMirroringDevice(device));

    internal bool CanToggleMirroringControl(string? udid, bool wireless)
    {
        if (udid is null || (wireless && ProjectionManagesWirelessControl(udid))) return false;
        if (FindControl(udid) is { } control)
        {
            if (control.Starting || control.Stopping) return false;
            if (wireless ? control.WirelessEnabled : control.WiredEnabled) return true;
        }

        var state = _sessions.Get(udid);
        var device = Devices.FirstOrDefault(candidate => DeviceViewModel.UdidEquals(candidate.Udid, udid));
        return wireless ? IsMirroringVideoAvailable(state) && CanEnableWirelessControlFor(device)
                        : HasWiredControlSource(device, state) && CanEnableUsbControlFor(device);
    }

    private void ObserveMirroringVideo(DeviceCaptureState state, NativeCaptureStatus status)
    {
        var isMirroring = status.State == CaptureState.Streaming && status.HasDisplayGeometry;
        if (state.IsMirroring != isMirroring)
        {
            state.IsMirroring = isMirroring;
            RefreshSourceCardMirroring(state.Udid);
        }
        var hasVideo = isMirroring && !state.VideoProtected;
        // VideoFrames counts encoded samples. The decoder can still be waiting
        // for its first displayable frame after receiving those samples.
        var audioBeforeFirstFrame = status.State == CaptureState.Streaming && status.IsVideoFramePending &&
            status.AudioPackets > 0 && !state.VideoProtected;
        if (state.HasMirroringVideo == hasVideo && state.HasAudioBeforeFirstFrame == audioBeforeFirstFrame) return;
        state.HasMirroringVideo = hasVideo;
        state.HasAudioBeforeFirstFrame = audioBeforeFirstFrame;
        if (ReferenceEquals(state, CurrentDeviceSession)) NotifyMirroringActionAvailability();
    }

    private void NotifyMirroringActionAvailability()
    {
        OnPropertyChanged(nameof(HasMirroringVideo));
        OnPropertyChanged(nameof(ProjectionPictureActionText));
        OnPropertyChanged(nameof(CanStartUsbControl));
        OnPropertyChanged(nameof(CanStartWirelessControl));
        OnPropertyChanged(nameof(CanToggleWiredControl));
        OnPropertyChanged(nameof(CanToggleWirelessControl));
        OnPropertyChanged(nameof(WiredControlActionText));
        OnPropertyChanged(nameof(WirelessControlButtonText));
        OnPropertyChanged(nameof(WirelessControlActionText));
        OnPropertyChanged(nameof(CanToggleUsbControl));
        ToggleUsbControlCommand?.NotifyCanExecuteChanged();
    }
}
