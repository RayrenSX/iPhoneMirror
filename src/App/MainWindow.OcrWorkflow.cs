using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private OcrWorkflowWindow? _workflow;
    private WorkflowDraft? _workflowDraft;
    private readonly Dictionary<string, OcrWorkflowWindow> _deviceWorkflows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorkflowDraft> _deviceDrafts = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkflowSessions _workflowSessions = new();
    private bool EditingWorkflowKey => _workflow?.IsEditingHotkey == true || _deviceWorkflows.Values.Any(w => w.IsEditingHotkey);

    private void RecordWorkflowInput(string device, string action, double x, double y, int rotation)
    {
        if (!_workflowSessions.Recording(device)) return;
        var p = BluetoothMouseOrientationMapper.ApplyAbsoluteQuarterTurn(x, y, (rotation % 4 + 4) % 4);
        _workflowSessions.Input(device, action, p.X, p.Y);
    }
    private readonly WorkflowLibrary _workflowLibrary = new();
    private readonly Dictionary<int, (SavedWorkflow Flow, KeyboardShortcut Key)> _workflowHotkeys = [];
    private int _nextWorkflowHotkey = 0x5200;
    private bool _workflowHotkeysSuspended;

    private void OnFlowClick(object sender, RoutedEventArgs e) => OpenWorkflow(this);

    internal void OpenWorkflow(Window owner) => ShowWorkflow(owner);

    private OcrWorkflowWindow ShowWorkflow(Window owner, string? device = null)
    {
        var existing = device == null ? _workflow : _deviceWorkflows.GetValueOrDefault(device);
        if (existing != null)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }
        var draft = device == null ? _workflowDraft : _deviceDrafts.GetValueOrDefault(device);
        var window = new OcrWorkflowWindow(() => WorkflowSource(device), draft, _workflowLibrary,
            () => _viewModel.Devices.Where(d => !d.IsMediaCast || d.IsWireless)
                .Select(d => new WorkflowDevice(d.Udid, d.DisplayName)).ToArray(), WorkflowSource,
            SaveWorkflow, DeleteWorkflow, GetWorkflowAppsAsync, device, _workflowSessions);
        if (device == null && owner.IsVisible && owner.WindowState != WindowState.Minimized) window.Owner = owner;
        window.ShortcutEntryFocusChanged += SetWorkflowHotkeyCapture;
        window.Activated += (_, _) => SetWorkflowHotkeyCapture(window.HasHotkeyFocus);
        window.Deactivated += (_, _) => SetWorkflowHotkeyCapture(false);
        window.Closed += (_, _) =>
        {
            SetWorkflowHotkeyCapture(false);
            if (device == null)
            {
                _workflowDraft = window.Draft;
                _workflow = null;
            }
            else
            {
                _deviceDrafts[device] = window.Draft;
                _deviceWorkflows.Remove(device);
            }
        };
        if (device == null) _workflow = window;
        else _deviceWorkflows[device] = window;
        window.Show();
        return window;
    }

    private Task<WorkflowInstalledApp[]> GetWorkflowAppsAsync(string? source, CancellationToken token)
    {
        var device = source is null ? _viewModel.SelectedDevice : _viewModel.Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, source));
        return device is not null ? _viewModel.GetWorkflowAppsAsync(device, token) :
            throw new InvalidOperationException(LocalizationService.Get("MappingNoDevice"));
    }

    private WorkflowSource? WorkflowSource(string? id)
    {
        var target = id is null ? _viewModel.SelectedDevice :
            _viewModel.Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, id));
        if (target is null || target is { IsMediaCast: true, IsWireless: false } ||
            target.State == Interop.ConnectionState.Disconnected) return null;
        var device = target.Udid;
        var session = _viewModel.GetDeviceSessionHandle(device);
        bool Current() => !_shutdownStarted && !_bossKeyHidden && target.State != Interop.ConnectionState.Disconnected &&
            (id is not null || DeviceViewModel.UdidEquals(_viewModel.SelectedDevice?.Udid, device));
        bool FrameCurrent() => Current() && _viewModel.CanCopyDeviceScreenText(device, session);
        if (!Current()) return null;
        var routePreferences = _viewModel.ControlPreferencesFor(device);
        var geometry = _viewModel.GetIndependentSourceGeometry(device, session);
        bool GeometryCurrent() => FrameCurrent() && geometry == _viewModel.GetIndependentSourceGeometry(device, session) &&
            routePreferences.HasSameDirection(_viewModel.ControlPreferencesFor(device));
        (double X, double Y) Transform(double x, double y, uint width, uint height) =>
            BluetoothMouseOrientationMapper.MapNormalized(x, y, width, height, 0,
                (BluetoothMouseDirection)routePreferences.PortraitDirection, (BluetoothMouseDirection)routePreferences.LandscapeDirection,
                routePreferences.ReverseHorizontal, routePreferences.ReverseVertical);
        return new(target.DisplayName, _viewModel.CreateDeviceScreenshotCapture(device, includeOrientation: true), Current,
            (width, height) => _viewModel.CaptureTouchRoute(device, GeometryCurrent, (x, y) => Transform(x, y, width, height)),
            (step, guard) => CaptureWorkflowCommand(target, step, () => Current() && guard()),
            FrameCurrent, _viewModel.AutomationPhysicalId(device),
            (width, height) => _viewModel.CapturePinchZoomRoute(device, GeometryCurrent, (x, y) => Transform(x, y, width, height)));
    }

    private WorkflowCommand? CaptureWorkflowCommand(DeviceViewModel target, WorkflowStep step, Func<bool> canSend)
    {
        var device = target.Udid;
        var humanGuard = _viewModel.AutomationHumanGuard(device);
        bool Current() => canSend() && humanGuard();
        if (!Current()) return null;
        if (step.Action == WorkflowAction.SwipeBack)
        {
            var back = _viewModel.CaptureNavigationRoute(device, Current);
            if (back is null) return null;
            var (tap, readFrame, tablet) = CaptureSwipeBackTarget(back);
            return new(back.IsCurrent, token => ExecuteSwipeBackAsync(back, tap, readFrame, tablet, token));
        }
        if (step.EndsConnection)
        {
            if (!DeviceActionService.CanExecute(target)) return null;
            bool PowerCurrent() => Current() && DeviceActionService.CanExecute(target) && _viewModel.Devices.Contains(target);
            return new(PowerCurrent, async token =>
            {
                if (!PowerCurrent() || !_deviceActionsInProgress.Add(device)) return false;
                try
                {
                    using var admission = _viewModel.AutomationOwnership.EnterInput(_viewModel.AutomationPhysicalId(device));
                    await ExecuteDeviceAction(device, step.Action == WorkflowAction.Restart ? DeviceAction.Restart : DeviceAction.Shutdown, token);
                    return true;
                }
                finally { _deviceActionsInProgress.Remove(device); }
            });
        }
        if (step.AppCommand)
            return _viewModel.CaptureWorkflowAppCommand(target, step, Current);

        var route = _viewModel.CaptureDirectKeyboardRoute(device, includeTouchOnly: step.Action != WorkflowAction.Key);
        if (route is null) return null;
        bool RouteCurrent() => Current() && route.IsCurrent();
        Func<CancellationToken, Task<bool>> send;
        switch (step.Action)
        {
            case WorkflowAction.Paste when route.PasteTextAsync is not null && route.Session is UsbTouchBridgeHost bridge:
                send = async token =>
                {
                    await bridge.SendPasteTextAsync(step.Value, token, RouteCurrent);
                    return true;
                };
                break;
            case WorkflowAction.Key when WorkflowStep.ParseKeys(step.Value, false) is { } chord &&
                _viewModel.CanSendWorkflowKey(route):
                send = async token =>
                {
                    var usages = route.Transport == "BluetoothDirect" ? [(byte)chord.Key] :
                        Enumerable.Range(0, 4).Where(bit => (chord.Modifiers & (1u << bit)) != 0)
                            .Select(bit => (byte)(0xE0 + bit)).Append((byte)chord.Key).ToArray();
                    try
                    {
                        await route.SendAsync((byte)chord.Modifiers, usages, () => !token.IsCancellationRequested && RouteCurrent());
                        await Task.Delay(65, token);
                    }
                    finally { await route.SendAsync(0, [], null); }
                    return true;
                };
                break;
            case WorkflowAction.Wake when target.IsWireless:
                send = async token =>
                {
                    if (!_viewModel.IsWirelessScreenOff(device)) return true;
                    bool CanWake() => !token.IsCancellationRequested && RouteCurrent() && _viewModel.IsWirelessScreenOff(device);
                    var button = GetIndigoButton(BluetoothShortcutAction.LockScreen)!.Value;
                    if (route.Transport == "BluetoothDirect")
                        await _viewModel.SendBluetoothConsumerShortcutAsync(button.Code, button.HoldMs, device, CanWake);
                    else
                        await SendUsbButtonPulseAsync(button, route, CanWake);
                    return true;
                };
                break;
            case WorkflowAction.Mute:
                send = async token =>
                {
                    if (route.Transport == "BluetoothDirect")
                        await _viewModel.SendBluetoothConsumerShortcutAsync(CoreDeviceTouchProtocol.IndigoMute, 50, device,
                            () => !token.IsCancellationRequested && RouteCurrent());
                    else
                        await SendUsbButtonPulseAsync((CoreDeviceTouchProtocol.IndigoConsumerUsagePage,
                            CoreDeviceTouchProtocol.IndigoMute, 50), route, () => !token.IsCancellationRequested && RouteCurrent());
                    return true;
                };
                break;
            default:
                if (!Enum.TryParse<BluetoothShortcutAction>(step.Action.ToString(), out var shortcut) ||
                    shortcut == BluetoothShortcutAction.Dock && !IsIPadControlTarget(device)) return null;
                if (route.Transport == "BluetoothDirect" && !_viewModel.CanSendWorkflowBluetoothShortcut(
                    shortcut == BluetoothShortcutAction.AppSwitcher, SystemShortcutUsage(shortcut) != 0)) return null;
                send = token => DispatchSystemShortcutAsync(shortcut, route, () => !token.IsCancellationRequested && RouteCurrent());
                break;
        }
        if (step.Action is WorkflowAction.Mute or WorkflowAction.Wake && route.Transport == "BluetoothDirect" &&
            !_viewModel.CanSendWorkflowBluetoothShortcut(false, false)) return null;
        return new(RouteCurrent, async token =>
        {
            var gate = KeyboardSessionGate(route);
            await gate.WaitAsync(token);
            try { return RouteCurrent() && await send(token); }
            finally
            {
                try { await RestoreDirectKeyboardStateAsync(route, RouteCurrent); }
                finally { gate.Release(); }
            }
        });
    }

    private void RegisterWorkflowHotkeys()
    {
        if (Application.Current is not App { IsUiPreviewMode: false }) return;
        try
        {
            foreach (var profile in _workflowLibrary.Load())
                if (ParseWorkflowHotkey(profile.Hotkey) is { } key && !TryRegisterWorkflowHotkey(profile, key))
                    _viewModel.AddUiLog(LocalizationService.Format("FlowHotkeyUnavailable", profile.Hotkey));
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("workflow", "library_load_failed", error);
            _viewModel.AddUiLog(LocalizationService.Get("FlowLibraryError"));
        }
    }

    private static KeyboardShortcut? ParseWorkflowHotkey(string hotkey) =>
        WorkflowStep.ParseKeys(hotkey, true) is { } chord ? new(chord.Modifiers, chord.Key) : null;

    private bool TryRegisterWorkflowHotkey(SavedWorkflow profile, KeyboardShortcut key)
    {
        if (_windowSource is null || IsReservedWorkflowHotkey(key) ||
            _workflowHotkeys.Values.Any(entry => entry.Key == key)) return false;
        var id = _nextWorkflowHotkey++;
        if (!RegisterHotKey(_windowSource.Handle, id, key.RegistrationModifiers, key.VirtualKey)) return false;
        _workflowHotkeys[id] = (profile, key);
        return true;
    }

    private bool IsReservedWorkflowHotkey(KeyboardShortcut key) =>
        AllConfiguredShortcutKeys.Contains(key) || key == PreviewInteractionHotkey ||
        key.Modifiers == KeyboardShortcut.Control && key.VirtualKey is 0x43 or 0x56 or 0x52 or 0x4C or 0x4D or 0x53 ||
        key == new KeyboardShortcut(KeyboardShortcut.Control | KeyboardShortcut.Shift, 0x50) ||
        key == new KeyboardShortcut(KeyboardShortcut.Alt, 0x43);

    private void SetWorkflowHotkeyCapture(bool capture)
    {
        if (_workflowHotkeysSuspended == capture || _windowSource is null) return;
        _workflowHotkeysSuspended = capture;
        foreach (var (id, entry) in _workflowHotkeys.ToArray())
        {
            if (capture) UnregisterHotKey(_windowSource.Handle, id);
            else if (!_shutdownStarted && !RegisterHotKey(_windowSource.Handle, id, entry.Key.RegistrationModifiers, entry.Key.VirtualKey))
            {
                _workflowHotkeys.Remove(id);
                _viewModel.AddUiLog(LocalizationService.Format("FlowHotkeyUnavailable", entry.Flow.Hotkey));
            }
        }
    }

    private void SaveWorkflow(SavedWorkflow profile)
    {
        SetWorkflowHotkeyCapture(false);
        var old = _workflowHotkeys.FirstOrDefault(pair => pair.Value.Flow.Id == profile.Id);
        var key = ParseWorkflowHotkey(profile.Hotkey);
        var reuse = old.Key != 0 && old.Value.Key == key;
        if (key is { } newKey && !reuse && !TryRegisterWorkflowHotkey(profile, newKey))
            throw new InvalidOperationException(LocalizationService.Format("FlowHotkeyUnavailable", profile.Hotkey));
        try { _workflowLibrary.Save(profile); }
        catch
        {
            if (key is { } attempted && !reuse)
                UnregisterWorkflowHotkey(_workflowHotkeys.First(pair => pair.Value.Key == attempted).Key);
            throw;
        }
        if (reuse) _workflowHotkeys[old.Key] = (profile, old.Value.Key);
        else UnregisterWorkflowHotkey(old.Key);
    }

    private void DeleteWorkflow(Guid id)
    {
        _workflowLibrary.Delete(id);
        UnregisterWorkflowHotkey(_workflowHotkeys.FirstOrDefault(pair => pair.Value.Flow.Id == id).Key);
    }

    private void UnregisterWorkflowHotkey(int id)
    {
        if (_workflowHotkeys.Remove(id) && _windowSource is not null)
            UnregisterHotKey(_windowSource.Handle, id);
    }

    private void UnregisterWorkflowHotkeys()
    {
        foreach (var id in _workflowHotkeys.Keys.ToArray()) UnregisterWorkflowHotkey(id);
    }

    private bool TryHandleWorkflowHotkey(nint id)
    {
        if (!_workflowHotkeys.TryGetValue((int)id, out var item)) return false;
        if (!_workflowHotkeysSuspended && !_bossKeyHidden && !_shutdownStarted && _shortcutSettingsWindow is null && !_mappingCapture.Waiting &&
            !EditingWorkflowKey)
            Dispatcher.BeginInvoke(() =>
            {
                if (!_shutdownStarted && !_bossKeyHidden && !EditingWorkflowKey &&
                    _workflowHotkeys.TryGetValue((int)id, out var current) && current.Flow.Id == item.Flow.Id)
                {
                    var window = _workflow is { IsVisible: true } existing && existing.WindowState != WindowState.Minimized
                        ? existing : ShowWorkflow(this);
                    _ = window.RunSavedAsync(current.Flow);
                }
            });
        return true;
    }
}
