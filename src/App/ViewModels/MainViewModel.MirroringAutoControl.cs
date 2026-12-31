using System.ComponentModel;
using System.Windows;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.ViewModels;

// WPF Selector indexes items by hash. A record's generated hash would include
// the mutable PropertyChanged delegate, so binding Label can break selection.
internal sealed class MirroringControlModeOption(ReverseControlMode mode, string resourceKey)
    : INotifyPropertyChanged
{
    public ReverseControlMode Mode { get; } = mode;
    public string Label => LocalizationService.Get(resourceKey);
    public override string ToString() => Label;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void NotifyLanguageChanged() =>
        PropertyChanged?.Invoke(this, new(nameof(Label)));
}

internal sealed partial class MainViewModel
{
    private readonly HashSet<string> _mirroringControlStartup = new(StringComparer.OrdinalIgnoreCase);
    private long _mirroringControlPreferenceGeneration;
    private string _mirroringAutoControlStatus = string.Empty;
    public string MirroringAutoControlStatus
    {
        get => LocalizationService.RefreshText(_mirroringAutoControlStatus);
        private set => Set(ref _mirroringAutoControlStatus, value);
    }

    public IReadOnlyList<MirroringControlModeOption> ControlMethods { get; } =
    [
        new(ReverseControlMode.Usb, "WiredControlLabel"),
        new(ReverseControlMode.Wireless, "WirelessControlLabel"),
        new(ReverseControlMode.Bluetooth, "BluetoothControlLabel"),
        new(ReverseControlMode.Automatic, "MirroringAutoControlAutomatic"),
    ];

    private static UpdateSettings? ControlSettings => (Application.Current as App)?.UpdateSettings;
    private static ReverseControlMode SavedAutoMode => ControlSettings?.MirroringAutoControlMode is
        ReverseControlMode.Usb or ReverseControlMode.Wireless or ReverseControlMode.Bluetooth or ReverseControlMode.Automatic
        ? ControlSettings.MirroringAutoControlMode : ReverseControlMode.None;

    public MirroringControlModeOption DefaultControlMethod
    {
        get => ControlMethods.FirstOrDefault(x => x.Mode == (ControlSettings?.PreferredControl ?? SavedAutoMode))
               ?? ControlMethods[0];
        set
        {
            if (value is null || !ControlMethods.Contains(value) || DefaultControlMethod == value) return;
            SaveControlPreferences(settings =>
            {
                settings.PreferredControl = value.Mode;
                settings.ReverseBackupOrder = false;
                if (AutoControlEnabled) settings.MirroringAutoControlMode = value.Mode;
            }, apply: AutoControlEnabled);
        }
    }

    public bool AutoControlEnabled
    {
        get => SavedAutoMode != ReverseControlMode.None;
        set
        {
            if (value == AutoControlEnabled) return;
            var preferred = DefaultControlMethod.Mode;
            SaveControlPreferences(settings =>
            {
                settings.PreferredControl = preferred;
                settings.MirroringAutoControlMode = value ? preferred : ReverseControlMode.None;
            }, apply: true);
        }
    }

    public bool ControlFallback
    {
        get => ControlSettings?.ControlFallback ?? true;
        set { if (ControlFallback != value) SaveControlPreferences(s => s.ControlFallback = value); }
    }

    public bool ShowControlConfirmation
    {
        get => ControlSettings?.ShowControlConfirmation ?? true;
        set { if (ShowControlConfirmation != value) SaveControlPreferences(s => s.ShowControlConfirmation = value); }
    }

    public bool QuietControlConnection
    {
        get => ControlSettings?.QuietControlConnection ?? false;
        set { if (QuietControlConnection != value) SaveControlPreferences(s => s.QuietControlConnection = value); }
    }

    public bool CanSwapBackups => ControlFallback && DefaultControlMethod.Mode != ReverseControlMode.Automatic;
    public string ControlBackupOrder
    {
        get
        {
            if (DefaultControlMethod.Mode == ReverseControlMode.Automatic) return L.Get("ControlFollowBackup");
            return string.Join(" → ", ControlOrder(DefaultControlMethod.Mode, true,
                ControlSettings?.ReverseBackupOrder == true).Select(TransportLabel));
        }
    }
    private RelayCommand? _swapBackupsCommand;
    public RelayCommand SwapBackupsCommand => _swapBackupsCommand ??= new(() =>
    {
        if (CanSwapBackups) SaveControlPreferences(s => s.ReverseBackupOrder = !s.ReverseBackupOrder);
    });

    private void SaveControlPreferences(Action<UpdateSettings> change, bool apply = false)
    {
        if (Application.Current is not App app) return;
        var settings = app.UpdateSettings;
        var previous = (settings.PreferredControl, settings.MirroringAutoControlMode, settings.ReverseBackupOrder,
            settings.ControlFallback, settings.ShowControlConfirmation, settings.QuietControlConnection);
        change(settings);
        var saved = app.SaveUpdateSettings();
        if (!saved)
            (settings.PreferredControl, settings.MirroringAutoControlMode, settings.ReverseBackupOrder,
                settings.ControlFallback, settings.ShowControlConfirmation, settings.QuietControlConnection) = previous;
        MirroringAutoControlStatus = saved ? "" : L.Get("SetupSaveFailed");
        foreach (var name in new[] { nameof(DefaultControlMethod), nameof(AutoControlEnabled), nameof(ControlFallback),
            nameof(ShowControlConfirmation), nameof(QuietControlConnection), nameof(ControlBackupOrder), nameof(CanSwapBackups) })
            OnPropertyChanged(name);
        NotifyUnifiedControl();
        if (!saved || !apply) return;
        ++_mirroringControlPreferenceGeneration;
        foreach (var state in _sessions.Values)
        {
            CancelPendingAutoControl(state.Udid);
            if (state.ControlStoppedByUser) continue;
            state.AutoControlAttempted = false;
            ScheduleMirroringControl(state);
        }
    }

    // Both foreground and independent-window sessions pass through these status
    // readers. Attempt once per native session, so a failed or manually stopped
    // control route is never restarted by the next polling tick.
    private void TryStartMirroringControl(DeviceCaptureState state, NativeCaptureStatus status)
    {
        state.AutoControlStreaming = status.State == CaptureState.Streaming && status.HasDisplayGeometry &&
            IsMirroringVideoAvailable(state);
        if (!state.AutoControlStreaming)
        {
            CancelPendingAutoControl(state.Udid);
            return;
        }
        ScheduleMirroringControl(state);
    }

    private bool AutoControlBusy(string id, ReverseControlMode mode) =>
        _nativeKeyboardChanging || IsDeviceControlBusy(id) || _bluetoothControlStarting ||
        _bluetoothControlStopping || _mirroringControlStartup.Contains(id) || _controlRequests.ContainsKey(id) ||
        (mode == ReverseControlMode.Bluetooth && (IsBusy ||
            !ControlFallback && (_connectingBluetoothDevice != null || _bluetoothControlEnabled)));

    private void ScheduleMirroringControl(DeviceCaptureState state)
    {
        if (_disposed || state.AutoControlAttempted || state.ControlStoppedByUser ||
            !state.AutoControlStreaming || !IsMirroringVideoAvailable(state)) return;
        var selectedMode = SavedAutoMode;
        if (selectedMode == ReverseControlMode.None || ProjectionManagesWirelessControl(state.Udid)) return;
        var mode = ResolveMirroringControlMode(selectedMode, state.Udid);
        if (mode == ReverseControlMode.None || SetupActive || !AutomationHumanAllowed(state.Udid)) return;
        if (HasActiveMirroringControl(state.Udid))
        {
            // Keep a manually established route under the user's control.
            // Stopping it later must not cause automatic startup on the next poll.
            state.AutoControlAttempted = true;
            return;
        }
        if (AutoControlBusy(state.Udid, mode)) return;
        state.AutoControlAttempted = true;
        var handle = state.Handle!;
        var version = state.ControlRequestVersion;
        var preferenceGeneration = _mirroringControlPreferenceGeneration;
        // Leave the capture polling/creation stack before starting control.
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsCurrentSession(state, handle) || state.ControlRequestVersion != version || preferenceGeneration != _mirroringControlPreferenceGeneration ||
                SavedAutoMode != selectedMode) return;
            // A discovery refresh or a pending frame may temporarily invalidate
            // the chosen route. No startup was attempted, so allow a later poll.
            if (HasActiveMirroringControl(state.Udid)) return;
            if (!state.AutoControlStreaming || !IsMirroringVideoAvailable(state) ||
                ResolveMirroringControlMode(selectedMode, state.Udid) != mode ||
                SetupActive || !AutomationHumanAllowed(state.Udid) || AutoControlBusy(state.Udid, mode))
            {
                state.AutoControlAttempted = false;
                return;
            }
            if (ProjectionManagesWirelessControl(state.Udid) ||
                !IsControlDeviceAvailable(Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, state.Udid))))
            {
                state.AutoControlAttempted = false;
                return;
            }
            _ = ConnectPreferredAsync(state, mode, automatic: true);
        }));
    }

    private ReverseControlMode ResolveMirroringControlMode(ReverseControlMode preference, string udid)
    {
        // USB AirPlay uses the wired source. The selected card can belong to a different stream.
        var device = Devices.FirstOrDefault(d => DeviceViewModel.UdidEquals(d.Udid, udid));
        if (device is null || device.IsMediaCast) return ReverseControlMode.None;
        if (preference != ReverseControlMode.Automatic) return preference;
        return IsUsbMirroringDevice(device) ? ReverseControlMode.Usb : ReverseControlMode.Wireless;
    }

    private bool HasActiveMirroringControl(string udid) => FindControl(udid)?.Enabled == true ||
        (_bluetoothControlEnabled && DeviceViewModel.UdidEquals(_bluetoothControlDeviceUdid, udid));
}
