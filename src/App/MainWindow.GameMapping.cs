using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private VirtualJoystickController? _stick;
    private RelativeMouseLookController? _look;
    private readonly HashSet<int> _gameKeys = [];
    private bool _gameRawMouseRegistered;
    private bool _gameCursorHidden;
    private bool IsGameCameraLocked => _look?.IsLocked == true;
    private void ConfigureGameInput()
    {
        ReleaseGameMapping();
        _stick = null;
        _look = null;
        var game = _mappingSettings.Game;
        if (!_mappingSettings.Enabled || !game.Enabled) return;
        var stick = new VirtualJoystickConfig { CenterX = game.StickX / 100.0,
            CenterY = game.StickY / 100.0, Radius = game.StickRadius / 100.0 };
        var look = new RelativeMouseLookConfig { CenterX = game.LookX / 100.0,
            CenterY = game.LookY / 100.0, InvertY = game.InvertY,
            SensitivityX = .0000055 * game.LookSpeed, SensitivityY = .0000055 * game.LookSpeed,
            ToggleVirtualKey = 0x71, AltToggleVirtualKey = null };
        stick.Validate();
        look.Validate();
        _stick = new(CaptureGameMappingRoute, stick);
        _look = new(CaptureGameMappingRoute, ApplyGameCameraPlatformLock, look);
    }

    private void ReleaseGameMapping()
    {
        _gameKeys.Clear();
        if (_look != null) _ = _look.UnlockAsync();
        if (_stick != null) _ = _stick.ReleaseAsync();
    }

    private bool GameInputAllowed => !_mappingClosing && CurrentKeyboardInputMode == KeyboardInputMode.Mapping && _mappingPick == null &&
        _mappingSettings.Enabled && _mappingSettings.Game.Enabled &&
        _viewModel.GetMappingTargetStatus() == "MappingReady" && MappingFocusAllows() &&
        (_keyboardForegroundWindow() == _windowSource?.Handle ||
         _keyboardForegroundWindow() == _secondaryMirrors.GetWindowHandle(_viewModel.SelectedDevice!.Udid));

    private bool TryHandleGameMappingKey(MappedKey key, bool down)
    {
        int vk = key.VirtualKey;
        if (!down && _gameKeys.Remove(vk))
        {
            _stick?.HandleKey(vk, false);
            return true;
        }
        if (!down || _look == null || _stick == null) return false;
        if (_gameKeys.Contains(vk)) return true;
        if (vk == 0x1B && IsGameCameraLocked) { ReleaseGameMapping(); return true; }
        if (!GameMappingSettings.UsesKey(vk) || !GameInputAllowed ||
            (_keyboardRouter.PressedModifiers & (KeyboardShortcut.Control | KeyboardShortcut.Alt | KeyboardShortcut.Windows)) != 0 ||
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return false;
        if (!_look.HandleToggleKey(vk, true, _keyboardForegroundWindow()) && !_stick.HandleKey(vk, true)) return false;
        _gameKeys.Add(vk);
        return true;
    }

    private void ApplyGameCameraPlatformLock(bool locked, nint previewHwnd)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyGameCameraPlatformLock(locked, previewHwnd));
            return;
        }

        var mainHwnd = _windowSource?.Handle ?? new WindowInteropHelper(this).Handle;
        if (locked)
        {
            if (!_rawMouseInputEnabled && mainHwnd != 0)
            {
                var devices = new[]
                {
                    new RawInputDevice
                    {
                        UsagePage = 0x01,
                        Usage = 0x02,
                        Flags = RidevInputSink | RidevNoLegacy,
                        Target = mainHwnd
                    }
                };
                _gameRawMouseRegistered = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            }

            if (!_gameRawMouseRegistered && !_rawMouseInputEnabled)
            {
                ReleaseGameMapping();
                return;
            }
            MainPreviewHost.SuppressMouseMove = true;
            MainPreviewHost.SuppressLegacyMouseButtons = true;
            Mouse.OverrideCursor = Cursors.None;

            var clipHwnd = previewHwnd != 0 ? previewHwnd : mainHwnd;
            if (clipHwnd != 0 && GameMappingGetClientRect(clipHwnd, out var rect))
            {
                var tl = new GameMappingPoint { X = rect.Left, Y = rect.Top };
                var br = new GameMappingPoint { X = rect.Right, Y = rect.Bottom };
                GameMappingClientToScreen(clipHwnd, ref tl);
                GameMappingClientToScreen(clipHwnd, ref br);
                var sr = new GameMappingRect { Left = tl.X, Top = tl.Y, Right = br.X, Bottom = br.Y };
                GameMappingClipCursor(ref sr);
            }

            if (!_gameCursorHidden)
            {
                GameMappingShowCursor(false);
                _gameCursorHidden = true;
            }
        }
        else
        {
            GameMappingClipCursorZero(IntPtr.Zero);
            Mouse.OverrideCursor = null;

            if (_gameCursorHidden)
            {
                GameMappingShowCursor(true);
                _gameCursorHidden = false;
            }

            if (_gameRawMouseRegistered && !_rawMouseInputEnabled)
            {
                var devices = new[]
                {
                    new RawInputDevice
                    {
                        UsagePage = 0x01,
                        Usage = 0x02,
                        Flags = RidevRemove,
                        Target = 0
                    }
                };
                _ = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RawInputDevice>());
                _gameRawMouseRegistered = false;
            }

            MainPreviewHost.SuppressMouseMove = _rawMouseInputEnabled;
            MainPreviewHost.SuppressLegacyMouseButtons = _rawMouseInputEnabled;
        }
    }

    private MappedTouchRoute? CaptureGameMappingRoute()
    {
        if (!Dispatcher.CheckAccess())
        {
            return Dispatcher.Invoke(CaptureGameMappingRoute);
        }

        if (_mappingClosing || !MappingFocusAllows() || _viewModel.GetMappingTargetStatus() != "MappingReady")
            return null;

        var geometry = MappingGeometry();
        var generation = _mappingGeneration;
        var foreground = _keyboardForegroundWindow();
        var focusGeneration = _mappingFocus?.Generation;
        var portrait = _viewModel.AppliedBluetoothPortraitMouseDirection;
        var landscape = _viewModel.AppliedBluetoothLandscapeMouseDirection;
        var reverseX = _viewModel.AppliedBluetoothMouseReverseHorizontal;
        var reverseY = _viewModel.AppliedBluetoothMouseReverseVertical;

        return _viewModel.CaptureMappingRoute(
            () => !_mappingClosing && generation == _mappingGeneration &&
                  foreground == _keyboardForegroundWindow() &&
                  focusGeneration == _mappingFocus?.Generation &&
                  MappingFocusAllows() && geometry == MappingGeometry(),
            (x, y) => BluetoothMouseOrientationMapper.MapNormalized(
                x, y, geometry.Width, geometry.Height, geometry.Rotation,
                portrait, landscape, reverseX, reverseY));
    }

    internal static (GameButtonTarget? Left, GameButtonTarget? Right, bool Move) DecodeGameMouse(
        ushort flags, GameMappingSettings game, bool includeMouseMovement) =>
        ((flags & RawMouseLeftDown) != 0 ? game.LeftButton : null,
         (flags & RawMouseRightDown) != 0 ? game.RightButton : null, includeMouseMovement);

    private bool TryHandleGameRawMouseInput(RawInput input, bool includeMouseMovement)
    {
        if (_look is null || !_look.IsLocked)
            return false;

        var virtualDesktop = (input.Mouse.Flags & 2) != 0;
        if (!GameInputAllowed) { ReleaseGameMapping(); return true; }
        // Movement may be coalesced, but each raw button transition is delivered once.
        var packet = DecodeGameMouse(input.Mouse.ButtonFlags, _mappingSettings.Game, includeMouseMovement);
        if (packet.Left is { } left) _ = TapGameButtonAsync(_look, left);
        if (packet.Right is { } right) _ = TapGameButtonAsync(_look, right);
        if (packet.Move) _look.AccumulateRawMouse(
            input.Header.Device,
            input.Mouse.Flags,
            input.Mouse.LastX,
            input.Mouse.LastY,
            GetSystemMetrics(virtualDesktop ? 78 : 0),
            GetSystemMetrics(virtualDesktop ? 79 : 1));

        return true;
    }

    private async Task TapGameButtonAsync(RelativeMouseLookController look, GameButtonTarget target)
    {
        try { await look.TapButtonAsync(target, _mappingExecutor); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DiagnosticLogger.ReverseControlWarning("keyboard_mapping", "game_button_failed",
                ("error", error.GetType().Name));
            _viewModel.SetKeyboardMappingStatus("MappingSendFailed");
            _mappingWindow?.SetRuntimeStatus("MappingSendFailed");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GameMappingRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GameMappingPoint { public int X, Y; }

    [DllImport("user32.dll", EntryPoint = "GetClientRect")]
    private static extern bool GameMappingGetClientRect(nint hWnd, out GameMappingRect lpRect);

    [DllImport("user32.dll", EntryPoint = "ClientToScreen")]
    private static extern bool GameMappingClientToScreen(nint hWnd, ref GameMappingPoint lpPoint);

    [DllImport("user32.dll", EntryPoint = "ClipCursor")]
    private static extern bool GameMappingClipCursor(ref GameMappingRect lpRect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor")]
    private static extern bool GameMappingClipCursorZero(nint lpRect);

    [DllImport("user32.dll", EntryPoint = "ShowCursor")]
    private static extern int GameMappingShowCursor(bool bShow);
}
