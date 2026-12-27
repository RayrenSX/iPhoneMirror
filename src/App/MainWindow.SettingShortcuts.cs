using System.Runtime.InteropServices;
using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private readonly Dictionary<Guid, (nint Window, string? Device, SettingShortcutTrigger Trigger, Action Restore)> _settingShortcutOverrides = [];
    private nint _settingMouseHook;
    private LowLevelKeyboardProc? _settingMouseHookProc;
    private readonly HashSet<string> _recordingShortcutSources = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<SettingShortcutBinding> ConfiguredSettingShortcuts =>
        (Application.Current as App)?.UpdateSettings.SettingShortcuts ?? [];

    private IEnumerable<KeyboardShortcut> AllConfiguredShortcutKeys =>
        GetConfiguredShortcuts().Values.Concat(ConfiguredSettingShortcuts.Select(binding => binding.Shortcut));

    private void ConfigureSettingShortcutBindings(List<RoutedShortcut> bindings)
    {
        ReleaseSettingShortcutOverrides();
        foreach (var binding in ConfiguredSettingShortcuts.Where(binding => binding.IsValid))
        {
            bool Available() => binding.Setting == PreviewShortcutSetting.ToggleComputerIme
                ? ImeShortcutAvailable
                : !_mappingClosing && !_bossKeyHidden && _shortcutSettingsWindow is null &&
                _mappingWindow?.IsEditing != true && !_mappingCapture.Waiting &&
                (_secondaryMirrors.ContainsWindow(_keyboardForegroundWindow()) ||
                 (binding.IsAction && !binding.IsClipboard && _mediaCastPreviewWindow is { Handle: not 0 } media && media.Handle == _keyboardForegroundWindow()) ||
                 (binding.UsesMainPreview && (binding.Setting == PreviewShortcutSetting.FullScreen
                    ? IsFullScreenShortcutForeground : IsLocalShortcutForeground)));
            if (binding.IsAction)
            {
                bindings.Add(new(binding.Shortcut, $"Setting:{binding.Id}", Available,
                    () => QueueKeyboardShortcut(() => RunProjectionShortcut(binding.Setting), Available)));
                continue;
            }
            bindings.Add(new(binding.Shortcut, $"Setting:{binding.Id}", Available, () =>
            {
                var window = _keyboardForegroundWindow();
                if (!Available()) return;
                if (_settingShortcutOverrides.TryGetValue(binding.Id, out var active))
                {
                    if (binding.Trigger != SettingShortcutTrigger.Toggle) return;
                    _settingShortcutOverrides.Remove(binding.Id);
                    active.Restore();
                    if (active.Window == window) return;
                }
                if (_secondaryMirrors.BeginTemporarySetting(window, binding) is { } restore)
                    _settingShortcutOverrides[binding.Id] = (window, _secondaryMirrors.DeviceForWindow(window), binding.Trigger, restore);
            }, () =>
            {
                if (binding.Trigger == SettingShortcutTrigger.Hold &&
                    _settingShortcutOverrides.Remove(binding.Id, out var held)) held.Restore();
            }));
        }
    }

    private void RunProjectionShortcut(PreviewShortcutSetting setting)
    {
        var foreground = _keyboardForegroundWindow();
        var mediaPreview = _mediaCastPreviewWindow is { Handle: not 0 } media && media.Handle == foreground ? media : null;
        var preview = mediaPreview ?? _secondaryMirrors.FindWindow(foreground);
        var source = mediaPreview is not null ? DeviceViewModel.MediaCastUdid :
            preview is null ? _viewModel.SelectedDevice?.Udid : _secondaryMirrors.DeviceForWindow(foreground);
        switch (setting)
        {
            case PreviewShortcutSetting.ToggleComputerIme:
                ToggleComputerIme();
                break;
            case PreviewShortcutSetting.AutoSyncDeviceClipboard:
            case PreviewShortcutSetting.ImageClipboard:
                var text = setting == PreviewShortcutSetting.AutoSyncDeviceClipboard;
                var enable = !(text ? _viewModel.AutoSyncDeviceClipboard : _viewModel.ImageClipboard);
                if (text) _viewModel.AutoSyncDeviceClipboard = enable;
                else _viewModel.ImageClipboard = enable;
                if ((text ? _viewModel.AutoSyncDeviceClipboard : _viewModel.ImageClipboard) != enable)
                    ShowPreviewFeedback(foreground, "SetupSaveFailed", null, null);
                else
                    ShowPreviewFeedback(foreground, enable ? "ClipboardSwitchOn" : "ClipboardSwitchOff", null, null,
                        LocalizationService.Get(text ? "ClipboardTextToggle" : "ClipboardImageToggle"));
                break;
            case PreviewShortcutSetting.Recording when source is not null:
                _ = ToggleShortcutRecordingAsync(source);
                break;
            case PreviewShortcutSetting.Screenshot:
                _ = CaptureSourceScreenshotAsync(source, preview, ScreenshotAction.SaveAs);
                break;
            case PreviewShortcutSetting.FullScreen:
                if (preview is not null) preview.ToggleFullScreen();
                else ToggleKeyboardFullScreen();
                break;
            case PreviewShortcutSetting.MuteWindow:
                preview?.ToggleWindowAudio();
                break;
            case PreviewShortcutSetting.RotateLeft:
                preview?.Rotate(-1);
                break;
            case PreviewShortcutSetting.RotateRight:
                preview?.Rotate(1);
                break;
            case PreviewShortcutSetting.FixWindow:
                preview?.ToggleFixedWindow();
                break;
        }
    }

    private async Task ToggleShortcutRecordingAsync(string source)
    {
        if (!_recordingShortcutSources.Add(source)) return;
        try
        {
            if (_viewModel.IsRecordingSource(source))
            {
                await _viewModel.StopRecordingAsync(source);
                if (_viewModel.PendingRecordingFor(source) is not null && !_mappingClosing)
                    OnMediaOutputSettingsRequested(source, 0);
            }
            else if (_viewModel.PendingRecordingFor(source) is not null)
            {
                OnMediaOutputSettingsRequested(source, 0);
                if (_mediaOutputSettingsWindow is { } output) await output.PromptToSaveRecordingAsync(force: true);
            }
            else
            {
                var result = await _viewModel.StartShortcutRecordingAsync(source);
                if (!result.Success) _viewModel.AddUiLog(result.Message);
            }
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("media_output", "recording_shortcut_failed", error);
            _viewModel.AddUiLog(LocalizationService.ErrorMessage(error, "MediaOutputOperationFailed"));
        }
        finally { _recordingShortcutSources.Remove(source); }
    }

    private void ReleaseSettingShortcutOverrides(nint window = 0, string? device = null, bool holdsOnly = false)
    {
        foreach (var (id, held) in _settingShortcutOverrides.ToArray())
            if ((window == 0 || held.Window == window) &&
                (!holdsOnly || held.Trigger == SettingShortcutTrigger.Hold) &&
                (device is null || string.Equals(held.Device, device, StringComparison.OrdinalIgnoreCase)))
            {
                _settingShortcutOverrides.Remove(id);
                held.Restore();
            }
    }

    private bool ProcessSettingMouseButton(int virtualKey, bool down)
    {
        ObserveKeyboardForeground();
        // A handoff clears the router. Retain the trigger until the physical
        // release so neither a repeated down nor its up reaches the device.
        if (_imeMouseButtons.Contains(virtualKey))
        {
            if (!down) _imeMouseButtons.Remove(virtualKey);
            return true;
        }
        if (!down) return _keyboardRouter.ReleaseMouseShortcut(virtualKey);
        // The global mouse adapter handles only the additional window settings.
        // Existing phone shortcuts retain their preview-specific input paths.
        var shortcut = ConfiguredSettingShortcuts.FirstOrDefault(binding => binding.VirtualKey == virtualKey &&
            binding.IsValid && binding.Shortcut.Modifiers == _keyboardRouter.PressedModifiers);
        if (shortcut is null || !_keyboardRouter.RouteShortcutTrigger(virtualKey)) return false;
        if (shortcut.Setting == PreviewShortcutSetting.ToggleComputerIme) _imeMouseButtons.Add(virtualKey);
        return true;
    }

    private void ReconcileSettingMouseHook()
    {
        var needed = !_mappingClosing && Application.Current is App { IsUiPreviewMode: false } &&
            ConfiguredSettingShortcuts.Any(binding => binding.IsValid && binding.Shortcut.IsMouse && binding.Shortcut.IsBound);
        if (!needed)
        {
            if (_settingMouseHook != 0) UnhookWindowsHookEx(_settingMouseHook);
            _settingMouseHook = 0;
            _imeMouseButtons.Clear();
            return;
        }
        if (_settingMouseHook != 0) return;
        _settingMouseHookProc ??= (code, message, data) =>
        {
            if (code >= 0)
            {
                var mouse = Marshal.PtrToStructure<SettingMouseData>(data);
                var key = (int)message switch
                {
                    0x204 or 0x205 => (int)KeyboardShortcut.MouseRight,
                    0x207 or 0x208 => (int)KeyboardShortcut.MouseMiddle,
                    0x20B or 0x20C => (mouse.Data >> 16) == 1
                        ? (int)KeyboardShortcut.MouseXButton1 : (int)KeyboardShortcut.MouseXButton2,
                    _ => 0,
                };
                if (key != 0 && ProcessSettingMouseButton(key, (int)message is 0x204 or 0x207 or 0x20B)) return 1;
            }
            return CallNextHookEx(_settingMouseHook, code, message, data);
        };
        _settingMouseHook = SetWindowsHookEx(14, _settingMouseHookProc, GetModuleHandle(null), 0);
        if (_settingMouseHook == 0)
            DiagnosticLogger.ReverseControlWarning("setting_shortcuts", "mouse_hook_install_failed",
                ("error", Marshal.GetLastWin32Error()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SettingMouseData
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal nuint Extra;
    }
}
