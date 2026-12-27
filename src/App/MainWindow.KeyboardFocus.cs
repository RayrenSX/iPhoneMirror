using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Models;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    // Invalidated on the dispatcher; read by transport workers as well. Reset
    // before waiting for the route lock so queued input cannot survive refocus.
    private long _keyboardInputGeneration;
    private readonly Func<nint> _keyboardForegroundWindow = GetForegroundWindow;
    private readonly Func<nint> _keyboardFocusedWindow = GetFocus;
    private string? _keyboardStateUdid;
    private bool _keyboardFocusSuspended;
    private nint _independentAltMoveWindow;
    private string? ActiveInputDeviceUdid => _activeControlWindow != 0
        ? _activeControlUdid : _viewModel.SelectedDevice?.Udid;

    private void FocusControlDevice(string? udid, nint window)
    {
        _keyboardFocusSuspended = false;
        var previous = _activeControlUdid ?? _keyboardStateUdid;
        if (_activeControlWindow != window || !DeviceViewModel.UdidEquals(previous, udid))
        {
            if (previous is not null)
            {
                HandleControlKeyboardInput(new PreviewKeyboardEventArgs(PreviewKeyboardKind.Reset, 0), previous);
                _ = HandleUsbPointerInputAsync(new PreviewPointerEventArgs(PreviewPointerKind.Reset, 0, 0, 0, 0), previous);
                if (_viewModel.IsBluetoothControlTarget(previous))
                    _ = _viewModel.SendBluetoothMouseAsync(0, 0, expectedTargetDeviceUdid: previous);
            }
            ResetControlRouteState();
            _keyboardStateUdid = udid;
        }
        _activeControlUdid = udid;
        _activeControlWindow = window;
        if (previous is not null && !DeviceViewModel.UdidEquals(previous, udid) &&
            _keyboardRouter.RequestedMode == Services.KeyboardInputMode.Direct)
        {
            // Different devices have independent writers. Old-device cleanup
            // remains captured in _keyboardHandoff (mapping takeover waits for
            // it), while fresh keys can reach the new device. Retired physical
            // keys remain quarantined and never migrate to this device.
            _keyboardRouter.CompleteHandoff(_keyboardRouter.Generation);
        }
        _viewModel.SetControlInputDevice(udid);
        ApplyBluetoothControlInputState(activateIndependentWindow: false);
    }

    private Func<bool> CaptureKeyboardSendGuard(nint sourceWindow) =>
        CaptureKeyboardOwnerSendGuard(sourceWindow, Services.KeyboardInputMode.Direct);

    private Func<bool> CaptureKeyboardOwnerSendGuard(nint sourceWindow, Services.KeyboardInputMode owner)
    {
        var generation = Volatile.Read(ref _keyboardInputGeneration);
        var modeGeneration = KeyboardInputModeGeneration;
        var foregroundWindow = _keyboardForegroundWindow;
        // No WPF properties or device dictionaries may be read on the BLE
        // worker. Route/focus resets invalidate this immutable snapshot.
        return () => generation == Volatile.Read(ref _keyboardInputGeneration) &&
            modeGeneration == KeyboardInputModeGeneration &&
            _keyboardRouter.Mode == owner &&
            sourceWindow != 0 && sourceWindow == foregroundWindow();
    }

    private Func<bool> CapturePointerSendGuard(nint sourceWindow)
    {
        var generation = Volatile.Read(ref _keyboardInputGeneration);
        var foregroundWindow = _keyboardForegroundWindow;
        return () => generation == Volatile.Read(ref _keyboardInputGeneration) &&
            sourceWindow != 0 && sourceWindow == foregroundWindow();
    }

    private nint GetControlKeyboardWindow(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return 0;
        var independentWindow = _secondaryMirrors.GetWindowHandle(udid);
        if (independentWindow != 0) return independentWindow;
        if (_activeControlWindow != 0)
            return DeviceViewModel.UdidEquals(_activeControlUdid, udid)
                ? _activeControlWindow : 0;
        return DeviceViewModel.UdidEquals(_viewModel.SelectedDevice?.Udid, udid)
            ? _windowSource?.Handle ?? 0 : 0;
    }

    private bool CanForwardControlKeyboard(string? udid, nint sourceWindow)
        => _mappingWindow?.IsEditing != true && IsControlWindowForeground(udid, sourceWindow) &&
            (sourceWindow != _windowSource?.Handle || !IsMainKeyboardEditorFocused());

    private bool CanForwardControlPointer(string? udid, nint sourceWindow)
        => !_keyboardFocusSuspended && sourceWindow != Volatile.Read(ref _independentAltMoveWindow) &&
            IsControlWindowForeground(udid, sourceWindow);

    private void ConfigureIndependentAltWindowMove(Windows.NativePreviewWindow preview)
    {
        preview.BackgroundInputEnabled = () => _viewModel.BackgroundPreviewInput && !_bossKeyHidden &&
            !_mappingClosing && _mappingWindow?.IsEditing != true && _shortcutSettingsWindow is null;
        preview.BackgroundPointerInput = input => OnBackgroundPointer(preview, input);
        preview.ActivationChanged += active =>
        {
            if (active) ReleaseBackgroundTouches(preview);
        };
        preview.ReadAltKeyFromHook = () => _keyboardHook == 0 ? null :
            (_keyboardRouter.PressedModifiers & Services.KeyboardShortcut.Alt) != 0;
        preview.AltPointerModeChanged += active =>
        {
            var hwnd = preview.Handle;
            if (!active && Volatile.Read(ref _independentAltMoveWindow) != hwnd) return;
            lock (_cursorClipSync)
                Volatile.Write(ref _independentAltMoveWindow, active ? hwnd : 0);
            if (hwnd == _activeControlWindow && IsBluetoothControlActive && !_bluetoothWindowMouseEnabled)
                ApplyBluetoothControlInputState(activateIndependentWindow: false);
        };
    }

    private bool IsControlWindowForeground(string? udid, nint sourceWindow)
    {
        // Compare the actual top-level HWND, not process ownership or WPF
        // IsActive: native previews have their own HWNDs, and settings dialogs
        // in this same process must not feed the phone's keyboard.
        // Keyboard admission follows the actual foreground HWND. A delayed
        // activation notification must not keep a foreground preview disabled.
        // Pointer capture retains its separate suspension guard above.
        return _viewModel.AutomationHumanAllowed(udid) && !_bossKeyHidden &&
            sourceWindow != 0 &&
            _secondaryMirrors.AllowsControlInput(sourceWindow) &&
            sourceWindow == GetControlKeyboardWindow(udid) &&
            sourceWindow == _keyboardForegroundWindow();
    }

    private bool IsMainKeyboardEditorFocused() =>
        _imeHost?.HasFocus != true &&
        (MainPreviewHost.WindowHandle == 0 || _keyboardFocusedWindow() != MainPreviewHost.WindowHandle) &&
        (IsRightWorkspacePanelVisible || Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox or ButtonBase or Slider);

    private void OnMainKeyboardFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_activeControlWindow == 0 && IsMainKeyboardEditorFocused()) ResetKeyboardOwnership();
    }

    // Used only by F11/Esc. Device full screen collapses every workspace
    // panel, so no text entry there can keep Esc/F11 from the router.
    private bool IsFullScreenShortcutTextEntryFocused() =>
        !(_isFullScreen && !_viewModel.IsMediaCastSelected) &&
        (MainPreviewHost.WindowHandle == 0 || _keyboardFocusedWindow() != MainPreviewHost.WindowHandle) &&
        Keyboard.FocusedElement is TextBoxBase or PasswordBox;

    private void DisposeKeyboardInputSubscriptions()
    {
        CloseImeHost();
        MainPreviewHost.KeyboardInput -= OnControlKeyboardInput;
        _secondaryMirrors.KeyboardInput -= OnIndependentKeyboardInput;
        _secondaryMirrors.KeyboardFocusChanged -= OnIndependentKeyboardFocusChanged;
        Deactivated -= OnMainKeyboardDeactivated;
        Activated -= OnMainKeyboardActivated;
        PreviewGotKeyboardFocus -= OnMainKeyboardFocusChanged;
        PreviewTextInput -= OnRemoteTextInput;
        ClearControlText();
    }

    private bool IsControlKeyboardForeground
    {
        get
        {
            var udid = _activeControlWindow != 0 ? _activeControlUdid :
                _viewModel.SelectedDevice?.Udid;
            return CanForwardControlKeyboard(udid, GetControlKeyboardWindow(udid));
        }
    }

    private void OnMainKeyboardDeactivated(object? sender, EventArgs e)
    {
        if (_activeControlWindow == 0) CancelImeSwitch();
        _mouseShortcutButtons.Clear();
        _viewModel.SetControlInputDevice(null);
        UnregisterDeviceHotkeys();
        if (_activeControlWindow == 0)
        {
            _keyboardFocusSuspended = true;
            ResetWindowBluetoothPointer(_viewModel.SelectedDevice?.Udid);
            HandleControlKeyboardInput(new PreviewKeyboardEventArgs(
                PreviewKeyboardKind.Reset, 0), _viewModel.SelectedDevice?.Udid);
            _ = HandleUsbPointerInputAsync(new PreviewPointerEventArgs(
                PreviewPointerKind.Reset, 0, 0, 0, 0), _viewModel.SelectedDevice?.Udid);
        }
    }

    private void OnMainKeyboardActivated(object? sender, EventArgs e) =>
        FocusControlDevice(_viewModel.SelectedDevice?.Udid, 0);

    private void OnIndependentKeyboardFocusChanged(string udid, nint hwnd, bool active)
    {
        if (!active)
        {
            if (_activeControlWindow == hwnd) CancelImeSwitch();
            ReleaseSettingShortcutOverrides(hwnd, holdsOnly: true);
            if (_activeControlWindow != hwnd ||
                !DeviceViewModel.UdidEquals(_activeControlUdid, udid)) return;
            _keyboardFocusSuspended = true;
            ResetWindowBluetoothPointer(udid);
            _mouseShortcutButtons.Clear();
            _viewModel.SetControlInputDevice(null);
            UnregisterDeviceHotkeys();
            HandleControlKeyboardInput(new PreviewKeyboardEventArgs(
                PreviewKeyboardKind.Reset, 0), udid);
            _ = HandleUsbPointerInputAsync(new PreviewPointerEventArgs(
                PreviewPointerKind.Reset, 0, 0, 0, 0), udid);
        }
        else
        {
            _secondaryMirrors.FindWindow(hwnd)?.RefreshAltWindowMove();
            FocusControlDevice(udid, hwnd);
        }
    }

    private static bool IsGlobalControlShortcut(Services.BluetoothShortcutAction action) =>
        action is Services.BluetoothShortcutAction.BossKey or
            Services.BluetoothShortcutAction.BluetoothControl or
            Services.BluetoothShortcutAction.WirelessControl or
            Services.BluetoothShortcutAction.WiredControl;

    private void UnregisterDeviceHotkeys()
    {
        if (_windowSource is null) return;
        foreach (var action in Enum.GetValues<Services.BluetoothShortcutAction>())
        {
            if (IsGlobalControlShortcut(action)) continue;
            var id = HotKeyId(action);
            if (_registeredHotKeyIds.Remove(id))
                UnregisterHotKey(_windowSource.Handle, id);
        }
    }

    private void RefreshDeviceHotkeys()
    {
        // Keyboard execution belongs exclusively to the shared hook/router.
        UnregisterDeviceHotkeys();
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
