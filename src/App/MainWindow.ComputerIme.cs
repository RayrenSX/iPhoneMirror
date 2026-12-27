using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private sealed record ImeSwitch(nint Window, DirectKeyboardRoute Route, bool Enabled, bool Mapping, bool Locked);
    private ImeSwitch? _imeSwitch;
    private ComputerImeHost? _imeHost;
    private DirectKeyboardRoute? _imeRoute;
    private bool _focusingIme;
    private readonly HashSet<int> _imeMouseButtons = [];
    private readonly HashSet<int> _imeHeldGameKeys = [];

    private bool ComputerImeActive => IsDirectKeyboardInputModeActive &&
        (_imeSwitch?.Enabled ?? _viewModel.UseComputerIme);

    private bool ImeShortcutAvailable => !_mappingClosing && !_bossKeyHidden &&
        _shortcutSettingsWindow is null && !_mappingCapture.Waiting && _mappingPick is null &&
        IsControlKeyboardForeground && _viewModel.IsUsbControlTarget(ActiveInputDeviceUdid);

    private void CloseImeHost()
    {
        var old = _imeHost;
        _imeHost = null;
        _imeRoute = null;
        old?.Dispose();
    }

    private void CancelImeSwitch()
    {
        var resume = _imeSwitch?.Mapping == true && _mappingSettings.HasActiveMappings;
        _imeSwitch = null;
        CloseImeHost();
        if (resume && !_mappingClosing) ChangeKeyboardOwner(KeyboardInputMode.Mapping, sampleHeldKeys: true);
    }

    private void ImeContextChanged(string? property)
    {
        if (_imeHost == null && _imeSwitch == null) return;
        if (property is nameof(MainViewModel.UseComputerIme) or nameof(MainViewModel.SelectedDevice) or
            nameof(MainViewModel.CurrentSessionHandle) or nameof(MainViewModel.IsCapturing) ||
            _imeSwitch?.Route.IsCurrent() == false || _imeRoute?.IsCurrent() == false)
        {
            ClearControlText();
            CancelImeSwitch();
        }
    }

    private async void ToggleComputerIme()
    {
        if (!ImeShortcutAvailable) return;
        var window = _keyboardForegroundWindow();
        var route = _viewModel.CaptureDirectKeyboardRoute(ActiveInputDeviceUdid);
        var previous = _imeSwitch;
        if (route?.PasteTextAsync == null || !route.IsCurrent())
        {
            CancelImeSwitch();
            ShowPreviewFeedback(window, "ComputerImeUnavailable", null, null);
            return;
        }

        bool resume = previous?.Mapping == true && _mappingSettings.HasActiveMappings;
        bool mapping = IsKeyboardMappingInputModeActive;
        if (previous != null && (previous.Window != window || !previous.Route.SameSession(route) ||
            !previous.Route.IsCurrent()))
        {
            CancelImeSwitch();
            return;
        }
        // Capture the lock before the normal ownership handoff releases all touches.
        if (mapping) _imeHeldGameKeys.UnionWith(_gameKeys);
        FlushControlText();
        _imeSwitch = previous != null ? null :
            new(window, route, mapping || !_viewModel.UseComputerIme, mapping, IsGameCameraLocked);

        var next = resume ? KeyboardInputMode.Mapping : KeyboardInputMode.Direct;
        ChangeKeyboardOwner(next, sampleHeldKeys: true);
        var generation = KeyboardInputModeGeneration;
        await _keyboardHandoff;
        if (!_keyboardRouter.Owns(generation, next) || window != _keyboardForegroundWindow() ||
            _mappingClosing || !route.IsCurrent() || !ImeShortcutAvailable) return;
        RefreshMappingStatus();
        RefreshMappingOverlays();
        if (resume && previous!.Locked && GameInputAllowed) _look?.Lock(window);
        ShowPreviewFeedback(window, resume ? "ComputerImeMappingRestored" :
            ComputerImeActive ? "ComputerImeOn" : "ComputerImeOff", null, null);
    }

    private static bool IsImeTextKey(int key) => key is 0x20 or >= 0x30 and <= 0x5A or
        >= 0x60 and <= 0x6F or 0x10 or 0xA0 or 0xA1 or 0x14 or >= 0xBA and <= 0xE2;

    private bool UseLocalImeKey(int key, nint window, DirectKeyboardRoute route)
    {
        if (!ComputerImeActive || route.PasteTextAsync is null || _keyboardHook == 0) return false;
        if (_imeSwitch is { } active && (active.Window != window || !active.Route.SameSession(route))) return false;
        // Application shortcuts are matched before this point. Keep device editing
        // keys on HID unless an ongoing composition needs them to edit/select.
        bool composing = _imeHost is { HasFocus: true, Composing: true };
        if (!composing && ((_keyboardRouter.PressedModifiers & (KeyboardShortcut.Control |
            KeyboardShortcut.Alt | KeyboardShortcut.Windows)) != 0 ||
            !IsImeTextKey(key))) return false;
        var parent = window == _windowSource?.Handle && MainPreviewHost.WindowHandle != 0
            ? MainPreviewHost.WindowHandle : window;
        if (_imeHost?.Parent != parent || _imeRoute?.SameSession(route) != true || !_imeRoute.IsCurrent())
        {
            CloseImeHost();
            _imeRoute = route;
            _imeHost = new ComputerImeHost(parent, text =>
            {
                if (_imeRoute == route && route.IsCurrent() && ComputerImeActive &&
                    CanForwardControlKeyboard(route.Target, window) && _imeHost?.HasFocus == true)
                    TryQueueControlText(text);
            });
        }
        _focusingIme = true;
        try { return _imeHost.Focus(); }
        finally { _focusingIme = false; }
    }
}
