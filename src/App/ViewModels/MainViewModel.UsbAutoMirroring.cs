using System.Windows;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private readonly UsbAutoMirroring _usbAutoMirroring = new(TimeProvider.System);
    private string _usbAutoMirroringStatus = string.Empty;

    public string UsbAutoMirroringStatus
    {
        get => LocalizationService.RefreshText(_usbAutoMirroringStatus);
        private set => Set(ref _usbAutoMirroringStatus, value);
    }

    public bool UsbAutoMirroringEnabled
    {
        get => Application.Current is App app && app.UpdateSettings.UsbAutoMirroring;
        set
        {
            if (Application.Current is not App app || UsbAutoMirroringEnabled == value) return;
            if (!app.TrySetUpdatePreference(s => s.UsbAutoMirroring, (s, enabled) => s.UsbAutoMirroring = enabled, value))
            {
                UsbAutoMirroringStatus = LocalizationService.Get("SetupSaveFailed");
                OnPropertyChanged();
                return;
            }
            UsbAutoMirroringStatus = string.Empty;
            _usbAutoMirroring.Reset();
            OnPropertyChanged();
            if (value && !app.IsUiPreviewMode) _ = RefreshAsync(forceDeviceEnumeration: true);
        }
    }

    public bool UsbAutoVirtualCameraEnabled
    {
        get => Application.Current is App app && app.UpdateSettings.UsbAutoVirtualCamera;
        set
        {
            if (Application.Current is not App app || UsbAutoVirtualCameraEnabled == value) return;
            var saved = app.TrySetUpdatePreference(s => s.UsbAutoVirtualCamera,
                (s, enabled) => s.UsbAutoVirtualCamera = enabled, value);
            UsbAutoMirroringStatus = saved ? string.Empty : LocalizationService.Get("SetupSaveFailed");
            OnPropertyChanged();
        }
    }

    internal event Action<DeviceViewModel, ulong>? UsbPreviewRequested;

    public bool UsbAutoPreviewEnabled
    {
        get => Application.Current is App app && app.UpdateSettings.UsbAutoPreview;
        set
        {
            if (Application.Current is not App app || UsbAutoPreviewEnabled == value) return;
            var saved = app.TrySetUpdatePreference(s => s.UsbAutoPreview,
                (s, enabled) => s.UsbAutoPreview = enabled, value);
            UsbAutoMirroringStatus = saved ? string.Empty : LocalizationService.Get("SetupSaveFailed");
            OnPropertyChanged();
        }
    }

    // One attempt per capture. A manual window close, camera stop or a conflicting output
    // must not trigger an unsolicited restart on the next status poll.
    internal static bool ClaimUsbCameraStart(DeviceCaptureState state, NativeCaptureStatus status)
    {
        if (state.Handle is not { IsClosed: false, IsInvalid: false } handle ||
            state.ExternalCapture is not null || DeviceViewModel.IsWirelessUdid(state.Udid) ||
            ReferenceEquals(state.AutoCameraAttemptedSession, handle) ||
            status.State != CaptureState.Streaming || status.IsVideoFramePending ||
            status.Width == 0 || status.Height == 0) return false;
        state.AutoCameraAttemptedSession = handle;
        return true;
    }

    private void ObserveUsbCameraStart(DeviceCaptureState state, NativeCaptureStatus status)
    {
        if (!ClaimUsbCameraStart(state, status) || _disposed ||
            Application.Current is not App { IsUiPreviewMode: false } || SetupActive ||
            SelectedDevice is not { } device || !IsUsbMirroringDevice(device) ||
            !DeviceViewModel.UdidEquals(device.Udid, state.Udid) || !AutomationHumanAllowed(state.Udid) ||
            IsMediaCasting) return;
        if (UsbAutoPreviewEnabled && !IsAutomationBackground)
            UsbPreviewRequested?.Invoke(device, state.Handle!.RawHandle);
        if (!UsbAutoVirtualCameraEnabled || AnyMediaOutputRunning || IsMediaOutputTransitioning) return;
        _ = StartUsbCameraOnceAsync(state, status.Width, status.Height);
    }

    private async Task StartUsbCameraOnceAsync(DeviceCaptureState state, uint width, uint height)
    {
        var session = state.Handle;
        try
        {
            var result = await StartVirtualCameraAsync(width, height, 30, automatic: true);
            if (!_disposed && ReferenceEquals(session, state.Handle) && ReferenceEquals(state, CurrentDeviceSession))
                UsbAutoMirroringStatus = result.Success ? string.Empty : result.Message;
        }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { }
    }

    private static bool IsUsbMirroringDevice(DeviceViewModel device) =>
        !device.IsWireless && !device.IsPairedNetwork && !device.IsMediaCast;

    private bool IsWaitingVirtualCameraSource(DeviceCaptureState state) =>
        state.ExternalCapture is null && !DeviceViewModel.IsWirelessUdid(state.Udid) &&
        _virtualCamera.IsRunning && DeviceViewModel.UdidEquals(_virtualCameraUdid, state.Udid);

    private bool CanStartAutomaticUsbMirroring(DeviceViewModel device) =>
        !_disposed && UsbAutoMirroringEnabled && !SetupActive && !IsMediaCasting &&
        Application.Current is not App { IsUiPreviewMode: true } &&
        DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid) &&
        IsUsbMirroringDevice(device) && device.Ready && !device.HasPendingWiredReadiness &&
        !_usbRestoreRecovery.IsBlocked(device.Udid) && AutomationHumanAllowed(device.Udid);

    private async Task TryStartAutomaticUsbMirroringAsync()
    {
        if (SelectedDevice is not { } device || IsBusy || HasSessionLifecycleOperationInProgress ||
            _sessions.Get(device.Udid) is { HasSession: true } || !CanStartAutomaticUsbMirroring(device) ||
            !_usbAutoMirroring.TryBegin(device.Udid)) return;
        await StartSelectedCaptureAsync(automatically: true);
    }

    private bool CanAutomaticallyRecoverUsbCapture(DeviceCaptureState state, NativeCaptureStatus status) =>
        UsbAutoMirroringEnabled && !SetupActive && state.ExternalCapture is null &&
        SelectedDevice is { } device && DeviceViewModel.UdidEquals(device.Udid, state.Udid) &&
        IsUsbMirroringDevice(device) && AutomationHumanAllowed(state.Udid) &&
        _usbAutoMirroring.CanRetry(state.Udid) &&
        (status.State == CaptureState.Stopped || status.FailureKind is CaptureFailureKind.UsbConnection or
            CaptureFailureKind.DeviceDisconnected or CaptureFailureKind.NoVideoFrames or
            CaptureFailureKind.VideoStream or CaptureFailureKind.Timeout ||
            CaptureErrorGuidance.IsDeviceSessionClosedWarning(status));

    private void ObserveAutomaticUsbStreaming(DeviceCaptureState state, NativeCaptureStatus status)
    {
        if (!UsbAutoMirroringEnabled || DeviceViewModel.IsWirelessUdid(state.Udid) ||
            state.ExternalCapture is not null) return;
        _usbAutoMirroring.Observe(state.Udid, status.State == CaptureState.Streaming && !status.IsVideoFramePending);
    }
}
