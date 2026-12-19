using System.Windows;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private (ulong Session, nint Window, DeviceFrameProfile Artwork, DeviceFrameHitTest Mask)? _mainPreviewFrame;

    private void ApplyMainPreviewAppearance()
    {
        var rounded = _viewModel.MainPreviewRoundedCorners;
        var visible = IsMainNativePreviewVisible;
        var session = _viewModel.CurrentSessionHandle;
        var window = MainPreviewHost.WindowHandle;
        var device = _viewModel.SelectedDevice;
        var model = device?.ProductType;
        var (width, height) = MainPreviewDimensions;
        DeviceFrameSelection? selection = null;
        if (_viewModel.MainPreviewPhoneFrame && visible && !_isFullScreen && device is not null &&
            (width == 0 || width != height))
            selection = DeviceFrameCatalog.Resolve(model, _secondaryMirrors.FrameAppearance(device), width, height);
        var wanted = selection?.Profile;

        var applied = true;
        var previous = _mainPreviewFrame;
        var sameTarget = previous is { } old && old.Session == session && old.Window == window;
        if (!sameTarget) _mainPreviewFrame = null;
        if (visible && session != 0 && window != 0)
        {
            if (wanted is not null && !ReferenceEquals(wanted, _mainPreviewFrame?.Artwork))
            {
                try
                {
                    var mask = new DeviceFrameHitTest(wanted);
                    applied = NativeCore.SetDeviceWindowFrameArtwork(session, window, wanted) &&
                        NativeCore.SetDeviceWindowPhoneFrame(session, window, true);
                    if (applied)
                    {
                        _mainPreviewFrame = (session, window, wanted, mask);
                        DiagnosticLogger.LogDuoFrame("main", selection!);
                    }
                }
                catch (Exception error)
                {
                    applied = false;
                    DiagnosticLogger.Exception("window", "main_preview_frame_failed", error);
                }
            }
            if ((wanted is null && sameTarget) || !applied)
            {
                applied = NativeCore.SetDeviceWindowPhoneFrame(session, window, false) && applied;
                _mainPreviewFrame = null;
            }
            var profile = rounded ? DeviceCornerProfileResolver.Resolve(model, width, height) : DeviceCornerProfile.Rectangular;
            _ = NativeCore.SetDeviceWindowCornerProfile(session, window, profile.RadiusRatio, profile.CurveExponent);
        }
        else _mainPreviewFrame = null;

        if (!ReferenceEquals(previous?.Artwork, _mainPreviewFrame?.Artwork) ||
            (previous is not null && !sameTarget))
        {
            MainPreviewHost.ReleasePointerCapture();
            OnControlPointerInput(this, new PreviewPointerEventArgs(PreviewPointerKind.Reset, 0, 0, 0, 0));
            CloseScreenTextSelection();
            RefreshMappingOverlays();
        }
        RefreshCompletePreviewFit();
        CompletePreviewStage.Opacity = _mainPreviewFrame is null ? 0.55 : 0.30;
        OnWorkspaceLayoutChanged(this, new RoutedEventArgs());
        _viewModel.MainPreviewPhoneFrameApplyFailed = !applied;
    }

    private (DeviceFrameProfile? Frame, int Rotation) GetMainPreviewDeviceFrame()
    {
        if (_mainPreviewFrame is not { } frame || frame.Session != _viewModel.CurrentSessionHandle ||
            frame.Window != MainPreviewHost.WindowHandle || _isFullScreen) return (null, 0);
        var (width, height) = MainPreviewDimensions;
        var expected = width > height ? 1 : 0;
        var rotation = NativeCore.GetDeviceWindowPhoneFrameOrientation(frame.Session, frame.Window);
        return (frame.Artwork, rotation >= 0 && (rotation & 1) == expected ? rotation : expected);
    }

    private Action? CaptureFrameButton(nint window, FrameButton button)
    {
        var target = ActiveInputDeviceUdid;
        if (!_viewModel.FrameButtonsEnabled || _shutdownStarted || _shortcutSettingsWindow != null ||
            _mappingWindow?.IsEditing == true || !CanForwardControlPointer(target, window)) return null;
        var route = _viewModel.CaptureDirectKeyboardRoute(target, includeTouchOnly: true);
        if (route is null || !route.IsCurrent() || (route.Transport == "BluetoothDirect"
            ? !_viewModel.CanSendWorkflowBluetoothShortcut(false, false) : route.SendButtonAsync is null)) return null;
        var guard = CapturePointerSendGuard(window);
        return () => _ = SendFrameButtonAsync(button, route, guard);
    }

    private async Task SendFrameButtonAsync(FrameButton hit, DirectKeyboardRoute route, Func<bool> guard)
    {
        bool Current() => guard() && route.IsCurrent();
        var key = hit.Key == hit.DeviceKey ? hit.Key :
            hit.KeyForTransport(route.Transport, ControlTargetProductType(route.Target));
        var button = key switch
        {
            FrameKey.VolumeUp => GetIndigoButton(BluetoothShortcutAction.VolumeUp)!.Value,
            FrameKey.VolumeDown => GetIndigoButton(BluetoothShortcutAction.VolumeDown)!.Value,
            FrameKey.LockScreen => GetIndigoButton(BluetoothShortcutAction.LockScreen)!.Value,
            _ => (Page: CoreDeviceTouchProtocol.IndigoConsumerUsagePage, Code: CoreDeviceTouchProtocol.IndigoMute, HoldMs: 50),
        };
        await _systemShortcutGate.WaitAsync();
        try
        {
            if (!Current()) return;
            var gate = KeyboardSessionGate(route);
            await gate.WaitAsync();
            try
            {
                if (!Current() || !_viewModel.FrameButtonsEnabled) return;
                if (route.Transport == "BluetoothDirect")
                    await _viewModel.SendBluetoothConsumerShortcutAsync(button.Code, button.HoldMs, route.Target, Current);
                else
                    await SendUsbButtonPulseAsync(button, route, Current);
            }
            finally { gate.Release(); }
        }
        catch (Exception error) { DiagnosticLogger.Exception("window", "frame_button_failed", error); }
        finally { _systemShortcutGate.Release(); }
    }

    private PreviewPointerEventArgs? MapMainPreviewFramePointer(PreviewPointerEventArgs input)
    {
        if (_mainPreviewFrame is not { } state || input.Kind == PreviewPointerKind.Reset ||
            input.SurfaceWidth <= 0 || input.SurfaceHeight <= 0) return input;
        var (frame, rotation) = GetMainPreviewDeviceFrame();
        if (frame is null || !HasLightweightContentDimensions) return input;
        if (input.Kind is PreviewPointerKind.ButtonDown or PreviewPointerKind.TouchDown or PreviewPointerKind.Wheel &&
            !state.Mask.Contains(rotation, input)) return null;
        var (width, height) = MainPreviewDimensions;
        var sourceInput = new PreviewPointerEventArgs(input.Kind, input.X, input.Y, input.Button, input.Wheel,
            input.SurfaceWidth, input.SurfaceHeight, width, height,
            input.Rotation, input.TouchId, input.SourceWindow)
        { WindowsButtons = input.WindowsButtons, MouseKeys = input.MouseKeys };
        return PhoneFrameGeometry.MapPointer(frame, rotation, sourceInput);
    }
}
