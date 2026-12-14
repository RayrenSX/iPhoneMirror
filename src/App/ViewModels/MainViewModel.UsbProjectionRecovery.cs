using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private async Task<bool> HandleFailedCaptureLockedAsync(DeviceCaptureState state,
        NativeSessionHandle failedHandle, NativeCaptureStatus status, bool lifecycleAlreadyOwned = false)
    {
        if (!IsCurrentSession(state, failedHandle)) return true;
        _usbAutoMirroring.RecordFailure(state.Udid);

        var device = CaptureErrorGuidance.IsUsbWriteTimeout(status) && !state.IsUsbWriteTimeoutRetry
            ? Devices.FirstOrDefault(candidate => DeviceViewModel.UdidEquals(candidate.Udid, state.Udid) &&
                !candidate.IsWireless && !candidate.IsPairedNetwork && !candidate.IsMediaCast)
            : null;
        if (device is null || (!lifecycleAlreadyOwned && !TryBeginSessionLifecycleOperation(state.Udid)))
        {
            var retry = CanAutomaticallyRecoverUsbCapture(state, status);
            if (retry) CaptureStatus = LocalizationService.Get("UsbAutoMirroringRetrying");
            await ReleaseFailedSessionLockedAsync(state, failedHandle, status);
            if (!retry && SelectedDevice is { } selected && IsUsbMirroringDevice(selected) &&
                DeviceViewModel.UdidEquals(selected.Udid, state.Udid) && UsbAutoMirroringEnabled)
                _usbAutoMirroring.Stop(state.Udid);
            return status.State == CaptureState.Stopped || retry && !_usbRestoreRecovery.IsBlocked(state.Udid);
        }

        try
        {
            if (!lifecycleAlreadyOwned) DeviceSessionRecoveryStateChanged?.Invoke(state.Udid, true);
            if (!await ReleaseFailedSessionLockedAsync(state, failedHandle, status) ||
                _disposed || _usbRestoreRecovery.IsBlocked(state.Udid))
                return false;

            state.IsStarting = true;
            NotifyCaptureSessionChanged();
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
                CaptureStatus = LocalizationService.Get("CaptureHandshaking");
            AddDiagnosticLog(AppLog.Event("usb_projection_recovery_begin",
                ("device", AppLog.Device(state.Udid))));
            var cancellation = _shutdownCancellation.Token;
            await DeviceActionService.ExecuteAsync(state.Udid, DeviceAction.RecoverWiredProjection, cancellation);
            cancellation.ThrowIfCancellationRequested();

            var settings = CaptureSessionStartSettings(state);
            var created = await _sessions.CreateAsync(() => CreateSession(device, settings), cancellation);
            if (created.ErrorCode == (int)NativeResult.UsbConfigurationRestoreWarning)
                _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
            if (!created.Success)
                throw new InvalidOperationException(created.Message);
            _sessions.SetHandle(state, created.Handle);
            state.IsUsbWriteTimeoutRetry = true;
            state.MarkVideoSettingsApplied(settings.RenderWidth, settings.RenderHeight,
                settings.FrameRate, settings.DecoderPreference, settings.Brightness,
                settings.Contrast, settings.Saturation, settings.Gamma);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, state.Udid))
            {
                IsCapturing = true;
                _activeCaptureUdid = state.Udid;
                NativeCore.SelectPreviewSession(state.Handle);
                OnPropertyChanged(nameof(CurrentSessionHandle));
                CaptureStatus = created.Message;
            }
            AddDiagnosticLog(AppLog.Event("usb_projection_recovery_retry_started",
                ("device", AppLog.Device(state.Udid))));
            return true;
        }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception error)
        {
            if (error is UsbConfigurationRestoreWarningException)
                _usbRestoreRecovery.MarkRecoveryRequired(state.Udid);
            DiagnosticLogger.Exception("capture", "usb_projection_recovery_failed", error,
                ("device", AppLog.Device(state.Udid)));
            return false;
        }
        finally
        {
            if (!lifecycleAlreadyOwned)
            {
                state.IsStarting = false;
                EndSessionLifecycleOperation(state.Udid);
                DeviceSessionRecoveryStateChanged?.Invoke(state.Udid, false);
            }
            NotifyCaptureSessionChanged();
        }
    }
}
