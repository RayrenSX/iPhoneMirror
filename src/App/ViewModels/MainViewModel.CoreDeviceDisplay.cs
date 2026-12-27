using System.Diagnostics;
using System.IO;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal Func<DeviceViewModel, CancellationToken, Task>? CoreDeviceMirrorStarter { get; set; }

    private bool UsesCoreDeviceProjection(string udid) =>
        _sessions.Get(udid) is { IsStopping: false, ExternalCapture: CoreDeviceCaptureFeed };

    // This bridge carries both input and video. Its lifetime belongs to the mirror,
    // including the interval before the decoder feed has been attached.
    internal bool ProjectionManagesWirelessControl(string? udid) => udid is not null &&
        (_sessions.Get(udid)?.ExternalCapture is CoreDeviceCaptureFeed ||
         (IsSessionLifecycleOperationInProgress(udid) && Devices.Any(device =>
             device.IsPairedNetwork && DeviceViewModel.UdidEquals(device.Udid, udid))));

    private async Task<bool> StartPairedNetworkSessionAsync(DeviceViewModel device, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_disposed || !Devices.Contains(device) || !CanQueueSessionLifecycleOperation(device) ||
            !TryBeginSessionLifecycleOperation(device.Udid)) return false;
        var ownsBusy = !IsBusy;
        if (ownsBusy) IsBusy = true;
        if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
            CaptureStatus = LocalizationService.Get("StartRequested");
        try
        {
            AddDiagnosticLog(AppLog.Event("capture_start_begin",
                ("device", AppLog.Device(device.Udid)), ("kind", "coredevice")));
            // Pairing and connection preparation acquire their own gates.
            // Never hold the native core gate while they are starting.
            await (CoreDeviceMirrorStarter ?? StartCoreDeviceMirrorAsync)(device, cancellation);
            return true;
        }
        finally
        {
            if (ownsBusy) IsBusy = false;
            EndSessionLifecycleOperation(device.Udid);
        }
    }

    private static string CoreDeviceMirrorFailureMessage(Exception error)
    {
        var key = (error as AutomationException)?.Code switch
        {
            "COREDEVICE_MIRROR_UNSUPPORTED" => "CoreDeviceMirrorUnsupported",
            "COREDEVICE_MIRROR_PHONE_BUSY" => "CoreDeviceMirrorPhoneBusy",
            "COREDEVICE_MIRROR_NO_FRAME" => "CoreDeviceMirrorNoFrame",
            "COREDEVICE_MIRROR_DISCONNECTED" or "SESSION_CHANGED" => "CoreDeviceMirrorDisconnected",
            "COREDEVICE_MIRROR_BUSY" => "CoreDeviceMirrorStopFirst",
            "DECODER_MISSING" => "CoreDeviceMirrorDecoder",
            _ => null,
        };
        return key is not null ? LocalizationService.Get(key) :
            error is InvalidOperationException ? error.Message : LocalizationService.Get("CoreDeviceMirrorFailed");
    }

    internal static CaptureFailureNotice CoreDeviceStartFailure(Exception error)
    {
        var stage = (error as AutomationException)?.Code switch
        {
            "DECODER_MISSING" => CaptureFailureStage.Decoder,
            "COREDEVICE_MIRROR_DISCONNECTED" or "SESSION_CHANGED" => CaptureFailureStage.DeviceDiscovery,
            _ => CaptureFailureStage.VideoStream,
        };
        return new(CoreDeviceMirrorFailureMessage(error), stage, (int)NativeResult.CaptureBackendUnavailable);
    }

    private async Task StartPairedNetworkCaptureAsync(DeviceViewModel device)
    {
        try { await StartPairedNetworkSessionAsync(device, _shutdownCancellation.Token); }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("capture", "coredevice_mirror_start_failed", error,
                ("device", AppLog.Device(device.Udid)));
            if (_disposed) return;
            var failure = CoreDeviceStartFailure(error);
            AddUiLog(LocalizationService.Format("StartFailedFormat", failure.Message));
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
                CaptureStatus = failure.Message;
            ShowWiredCaptureFailure(LocalizationService.Format("DeviceCaptureErrorTitleFormat", device.DisplayName),
                failure, device.Udid);
        }
    }

    internal string? CoreDeviceMirrorUnavailable(DeviceViewModel device)
    {
        if (Version.TryParse(device.OsVersion, out var version) && version.Major < 27)
            return "CoreDeviceMirrorUnsupported";
        if (device.IsMediaCast || device.IsDisconnected || !_identityResolver.Resolve(device).IsResolved)
            return "CoreDeviceMirrorPair";
        if (_sessions.AnySession && Devices.Any(source =>
                DeviceViewModel.UdidEquals(AutomationPhysicalId(source.Udid), AutomationPhysicalId(device.Udid)) &&
                _sessions.Get(source.Udid) is { HasSession: true }))
            return "CoreDeviceMirrorStopFirst";
        return null;
    }

    internal static string CoreDeviceConnectionFailure(DeviceControlSession? control)
    {
        if (control?.ControlStatus.Current?.Stage == ControlStage.WaitingForDeveloperMode)
            return LocalizationService.Get("UsbControlFailureDeveloperMode");
        if (control is { Failed: true } && !string.IsNullOrWhiteSpace(control.Status))
            return control.Status;
        // The binding was already verified. A transport failure is not evidence
        // that the user needs to pair the device again.
        return LocalizationService.Get("CoreDeviceMirrorFailed");
    }

    internal async Task StartCoreDeviceMirrorAsync(DeviceViewModel device, CancellationToken cancellation)
    {
        if (CoreDeviceMirrorUnavailable(device) is { } unavailable)
            throw new InvalidOperationException(LocalizationService.Get(unavailable));
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "tools", "CoreDevice", "iPhoneMirror.MediaDecoder.exe")))
            throw new InvalidOperationException(LocalizationService.Get("CoreDeviceMirrorDecoder"));

        var holdsCoreGate = false;
        var started = false;
        var ownsBusy = false;
        try
        {
            await PrepareDeviceHubConnectionAsync(device, cancellation, allowScreenStream: true);
            cancellation.ThrowIfCancellationRequested();
            var bridge = GetReadyDeviceHubBridge(device) ??
                throw new InvalidOperationException(CoreDeviceConnectionFailure(FindControl(device.Udid)));
            var wirelessControl = FindControl(device.Udid) is { } control &&
                ReferenceEquals(control.WirelessBridge, bridge) ? control : null;
            await _coreGate.WaitAsync(cancellation);
            holdsCoreGate = true;
            if (_disposed || !Devices.Contains(device))
                return;
            if (CoreDeviceMirrorUnavailable(device) is { } currentUnavailable)
                throw new InvalidOperationException(LocalizationService.Get(currentUnavailable));
            var state = GetOrCreateIndependentDeviceState(device);
            if (state.IsStarting || state.IsStopping)
                throw new InvalidOperationException(LocalizationService.Get("CoreDeviceMirrorStopFirst"));
            state.IsStarting = true;
            if (!IsBusy)
            {
                IsBusy = true;
                ownsBusy = true;
            }
            try
            {
                var settings = CaptureSessionStartSettings(state);
                var created = await _sessions.CreateAsync(() => _core.CreateExternalSession(device.Udid, settings.PlayAudio,
                    settings.Volume / 100.0, settings.RenderWidth, settings.RenderHeight, (uint)settings.FrameRate,
                    (uint)settings.DecoderPreference), cancellation);
                if (!created.Success || created.Handle is not { } handle)
                    throw new InvalidOperationException(created.Message);
                _sessions.SetHandle(state, handle);
                var adjustments = _core.SetDeviceImageAdjustments(handle,
                    settings.Brightness, settings.Contrast, settings.Saturation, settings.Gamma);
                if (!adjustments.Success) throw new InvalidOperationException(adjustments.Message);
                if (settings.Interpolation.Fps != 0)
                {
                    var interpolation = _core.SetDeviceInterpolation(handle, settings.Interpolation);
                    if (!interpolation.Success) throw new InvalidOperationException(interpolation.Message);
                }
                if (settings.AudioBuffer != ProjectionAudioBuffer.Default || settings.SyncAudioPreview)
                    _core.SetDeviceAudioPlaybackPreferences(handle, (uint)settings.AudioBuffer,
                        settings.SyncAudioPreview, deviceOutput: false);

                var feed = CreateCoreDeviceFeed(device, handle, bridge, wirelessControl);
                state.ExternalCapture = feed;
                await StartCoreDeviceProducerAsync(device, bridge, feed, cancellation);
                state.MarkVideoSettingsApplied(settings.RenderWidth, settings.RenderHeight, settings.FrameRate,
                    settings.DecoderPreference, settings.Brightness, settings.Contrast, settings.Saturation, settings.Gamma);
                state.IsStarting = false;
                if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, device.Udid))
                {
                    _activeCaptureUdid = device.Udid;
                    IsCapturing = true;
                    NativeCore.SelectPreviewSession(handle);
                    CaptureStatus = LocalizationService.Get("CaptureStreaming");
                }
                NotifyCaptureSessionChanged();
                OnPropertyChanged(nameof(CurrentSessionHandle));
                started = true;
                _ = ObserveCoreDeviceMirrorAsync(device, handle, feed, bridge, wirelessControl);
            }
            catch
            {
                await _sessions.StopAndDestroyAsync(state);
                throw;
            }
            finally { state.IsStarting = false; }
        }
        finally
        {
            if (ownsBusy) IsBusy = false;
            if (holdsCoreGate) _coreGate.Release();
            // Cancellation can race the bridge's ready signal before the feed
            // takes ownership. A media-capable reconnect may also be pending.
            if (!started && FindControl(device.Udid) is { } pending)
            {
                if (pending.WiredBridge?.AllowsScreenStream == true)
                    await DisableUsbControlAsync(pending);
                if (pending.WirelessBridge?.AllowsScreenStream == true)
                    await DisableWirelessControlAsync(pending);
            }
        }
    }

    private CoreDeviceCaptureFeed CreateCoreDeviceFeed(DeviceViewModel device, NativeSessionHandle handle,
        UsbTouchBridgeHost bridge, DeviceControlSession? wirelessControl)
    {
        var ownsScreenStream = bridge.AllowsScreenStream || bridge.AuthMode == "mediastream";
        return new CoreDeviceCaptureFeed(_core, handle, feed =>
            feed.IsRecovering && wirelessControl is not null && ReferenceEquals(FindControl(device.Udid), wirelessControl)
                ? DisableWirelessControlAsync(wirelessControl)
                : StopCoreDeviceProducerAsync(device.Udid, bridge, ownsScreenStream, feed.PipeName), separateAudio: true);
    }

    private Task StartCoreDeviceProducerAsync(DeviceViewModel device, UsbTouchBridgeHost bridge,
        CoreDeviceCaptureFeed feed, CancellationToken cancellation) => feed.StartProducerAsync(async token =>
    {
        var display = AppleDisplayCatalog.Find(device.ProductType);
        var width = display?.Width ?? 0;
        var height = display?.Height ?? 0;
        // Keep the panel's native dimensions across encoder tiers.
        await bridge.DeviceHubAsync("mirror_start", new { pipe = feed.PipeName, audioPipe = feed.AudioPipeName,
            width, height, panelWidth = width, panelHeight = height, directVideo = true },
            () => !_disposed && !token.IsCancellationRequested &&
                ReferenceEquals(GetReadyDeviceHubBridge(device), bridge), token);
        await feed.FirstFrame.WaitAsync(TimeSpan.FromSeconds(3), token);
    }, cancellation);

    private async Task StopCoreDeviceProducerAsync(string udid, UsbTouchBridgeHost bridge,
        bool ownsScreenStream, string pipe)
    {
        // A bridge launched for mirroring can acquire media auth again on
        // recovery even if the current connection uses direct HID.
        if (!ownsScreenStream && bridge.IsReady)
        {
            try
            {
                var result = await bridge.DeviceHubAsync("mirror_stop", new { pipe }, () => true, CancellationToken.None);
                if (!result.TryGetProperty("sharesControlMedia", out var shared) ||
                    shared.ValueKind != System.Text.Json.JsonValueKind.True)
                    return;
            }
            catch (Exception error) when (error is AutomationException or OperationCanceledException or TimeoutException or IOException)
            {
                DiagnosticLogger.Exception("capture", "coredevice_mirror_stop_failed", error);
            }
        }
        await RetireCoreDeviceMirrorBridgeAsync(udid, bridge, ownsScreenStream);
    }

    private async Task RetireCoreDeviceMirrorBridgeAsync(string udid, UsbTouchBridgeHost bridge, bool ownsScreenStream)
    {
        if (FindControl(udid) is not { } control) return;
        // Recovery can replace the process while the preview is still tearing
        // down. Cancel recovery for this phone's shared stream as well.
        if (ReferenceEquals(control.WiredBridge, bridge) || ownsScreenStream && control.WiredEnabled)
            await DisableUsbControlAsync(control);
        if (ReferenceEquals(control.WirelessBridge, bridge) || ownsScreenStream && control.WirelessEnabled)
            await DisableWirelessControlAsync(control);
    }

    private async Task ObserveCoreDeviceMirrorAsync(DeviceViewModel device, NativeSessionHandle handle,
        CoreDeviceCaptureFeed feed, UsbTouchBridgeHost bridge, DeviceControlSession? wirelessControl,
        long recoveredAt = 0)
    {
        var udid = device.Udid;
        DeviceCaptureState? Current() => !_disposed && !feed.ProducerCancellation.IsCancellationRequested &&
            _sessions.Get(udid) is { HasSession: true } state && state.MatchesSessionHandle(handle.RawHandle) &&
            ReferenceEquals(state.ExternalCapture, feed) ? state : null;
        try
        {
            await feed.Completion;
            if (Current() is null) return;
            if ((feed.Error is nameof(EndOfStreamException) or nameof(IOException)) &&
                (recoveredAt == 0 || Stopwatch.GetElapsedTime(recoveredAt) >= TimeSpan.FromSeconds(10)) &&
                wirelessControl is { WirelessEnabled: true, Stopping: false } &&
                IsControlBindingCurrent(wirelessControl, device, ControlStatusMode.Wireless))
            {
                var retired = feed;
                retired.IsRecovering = true;
                AddDiagnosticLog(AppLog.Event("coredevice_mirror_recovery_started", ("device", AppLog.Device(udid))));
                if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid))
                    CaptureStatus = LocalizationService.Get("CoreDeviceMirrorReconnecting");
                try
                {
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                        retired.ProducerCancellation, _shutdownCancellation.Token);
                    lifetime.CancelAfter(TimeSpan.FromMinutes(1));
                    await RecoverWirelessControlAsync(wirelessControl, bridge).WaitAsync(lifetime.Token);
                    await _coreGate.WaitAsync(lifetime.Token);
                    try
                    {
                        if (Current() is not { } state) return;
                        if (GetReadyDeviceHubBridge(device) is { } ready && !ReferenceEquals(ready, bridge) &&
                            ReferenceEquals(ready, wirelessControl.WirelessBridge))
                        {
                            bridge = ready;
                            feed = CreateCoreDeviceFeed(device, handle, bridge, wirelessControl);
                            state.ExternalCapture = feed;
                        }
                    }
                    finally { _coreGate.Release(); }

                    if (!ReferenceEquals(retired, feed))
                    {
                        await retired.DisposeAfterRecoveryAsync();
                        if (Current() is null) return;
                        await StartCoreDeviceProducerAsync(device, bridge, feed, _shutdownCancellation.Token);
                        if (Current() is null) return;
                        AddDiagnosticLog(AppLog.Event("coredevice_mirror_recovery_completed", ("device", AppLog.Device(udid))));
                        _ = ObserveCoreDeviceMirrorAsync(device, handle, feed, bridge, wirelessControl, Stopwatch.GetTimestamp());
                        return;
                    }
                }
                catch (OperationCanceledException) when (_disposed || Current() is null) { return; }
                catch (Exception error)
                {
                    DiagnosticLogger.Exception("capture", "coredevice_mirror_recovery_failed", error,
                        ("device", AppLog.Device(udid)));
                }
            }
            if (Current() is null) return;
            await StopDeviceSessionAsync(udid, handle.RawHandle, sourceInterrupted: true);
            if (DeviceViewModel.UdidEquals(SelectedDevice?.Udid, udid) && !HasCaptureSession)
                CaptureStatus = LocalizationService.Get("CoreDeviceMirrorDisconnected");
        }
        catch (Exception error) { DiagnosticLogger.Exception("capture", "coredevice_mirror_disconnected", error); }
    }

    internal bool IsIPhoneDuo(DeviceViewModel device) =>
        IsDuoProduct(device) || (_identityResolver.Resolve(device).AppleUdid is { Length: > 0 } appleUdid &&
            Devices.Any(candidate => DeviceViewModel.UdidEquals(candidate.Udid, appleUdid) && IsDuoProduct(candidate)));

    private static bool IsDuoProduct(DeviceViewModel device) =>
        string.Equals(device.ProductType, "iPhone19,4", StringComparison.OrdinalIgnoreCase);

    private (uint Width, uint Height) CoreDeviceControlPreviewSize(DeviceViewModel device)
    {
        // Older Duo DDIs omit the active-panel flag. Use the dimensions of
        // this device's live capture to disambiguate the built-in panels.
        if (_sessions.Get(device.Udid) is not { HasSession: true, IsStopping: false, Handle: { } handle } capture)
            return default;
        if (capture.LastDuoPanelGeometry is { Width: > 0, Height: > 0 } panel && IsIPhoneDuo(device))
            return panel;
        if (capture.SourceGeometry is { Width: > 0, Height: > 0 } geometry) return geometry;
        var status = _captureStatusReader(handle);
        return status.State == CaptureState.Streaming ? (status.Width, status.Height) : default;
    }

    // Rotation and folding reach the renderer before the next capture poll.
    // Invalidate gestures tied to the preceding layout before accepting new input.
    internal void ObserveRenderedPanel(DeviceViewModel device, ulong handle, uint width, uint height)
    {
        if (_disposed || handle == 0 || width == 0 || height == 0 ||
            _sessions.Get(device.Udid) is not { HasSession: true, IsStopping: false } state ||
            state.Handle?.RawHandle != handle) return;
        state.SourceGeometry = (width, height);
        if (CurrentSessionHandle == handle && ReferenceEquals(CurrentDeviceSession, state) &&
            !IsMediaCastSelected && !IsAudioOnlyAirPlay)
            SetSourceDimensions(width, height, showResolution: true);
        if (state.LastDuoPanelGeometry == (width, height) && IsIPhoneDuo(device))
            _ = UpdateCoreDeviceControlPreviewAsync(device.Udid, width, height);
    }

    // A renderer notification can arrive while a background status read is
    // in flight. Don't route the next touch back to the old panel on return.
    internal static void KeepNewerPanel(DeviceCaptureState state, long panelAtPoll,
        ref NativeCaptureStatus status)
    {
        if (status.State == CaptureState.Streaming && state.SourceGeometryRevision != panelAtPoll &&
            state.SourceGeometry is { Width: > 0, Height: > 0 } latest)
            (status.Width, status.Height) = latest;
    }

    // Startup and HID recovery can span a fold. Queue the latest panel on
    // the ready bridge's ordered writer before enabling its first touch.
    private void PrepareReadyControlBridge(DeviceViewModel device, UsbTouchBridgeHost bridge)
    {
        if (bridge.SupportsTouchDisplayPreview && _sessions.Get(device.Udid) is
            { HasSession: true, IsStopping: false, LastDuoPanelGeometry: { Width: > 0, Height: > 0 } panel }
            && IsIPhoneDuo(device))
            _ = SendPanelSizeAsync(bridge, device.Udid, panel.Width, panel.Height);
        CheckNativeKeyboardCapability(bridge);
    }

    private Task UpdateCoreDeviceControlPreviewAsync(string udid, uint width, uint height)
    {
        if (FindControl(udid) is not { } control) return Task.CompletedTask;
        var bridge = control.WiredEnabled ? control.WiredBridge : control.WirelessBridge;
        return SendPanelSizeAsync(bridge, udid, width, height);
    }

    private async Task SendPanelSizeAsync(UsbTouchBridgeHost? bridge, string udid, uint width, uint height)
    {
        if (bridge is not { SupportsTouchDisplayPreview: true, IsReady: true }) return;
        try { await bridge.UpdateTouchDisplayPreviewAsync(width, height, _shutdownCancellation.Token); }
        catch (OperationCanceledException) when (_shutdownCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DiagnosticLogger.ReverseControlWarning("touch_display", "preview_size_send_failed",
                ("device", AppLog.Device(udid)), ("error", AppLog.Error(error)));
        }
    }
}
