using System.ComponentModel;
using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed class ControlInputModeOption(ControlInputMode mode, string label, string hint)
    : INotifyPropertyChanged
{
    public ControlInputMode Mode { get; } = mode;
    public string Label => LocalizationService.Get(label);
    public string Hint => LocalizationService.Get(hint);
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void NotifyLanguageChanged() => PropertyChanged?.Invoke(this, new(string.Empty));
}

internal sealed partial class MainViewModel
{
    private RelayCommand? _reconnectControlCommand;
    private string? _inputModeSaveErrorDevice;
    public IReadOnlyList<ControlInputModeOption> ControlInputModes { get; } =
    [
        new(ControlInputMode.Auto, "ControlInputAuto", "ControlInputAutoHint"),
        new(ControlInputMode.Direct, "ControlInputDirect", "ControlInputDirectHint"),
        new(ControlInputMode.Indigo, "ControlInputIndigo", "ControlInputIndigoHint"),
        new(ControlInputMode.MediaStream, "ControlInputStream", "ControlInputStreamHint"),
    ];

    // USB and AirPlay can represent the same phone. Never associate an
    // opt-in with a display name, a temporary mirror ID or the first device.
    private string? ControlInputTarget => _identityResolver
        .ResolveControlBinding(SelectedDevice, ReverseControlMode.Usb)?.TargetStableId;
    private static ControlInputMode ControlInputModeFor(string? appleUdid) =>
        appleUdid is not null && Application.Current is App app &&
        app.UpdateSettings.ControlInputModes.TryGetValue(AppleDeviceIdentity.Key(appleUdid), out var mode) &&
        Enum.IsDefined(mode) ? mode : ControlInputMode.Auto;

    private bool OlderControlDevice =>
        Version.TryParse(SelectedDevice?.OsVersion, out var version) && version.Major < 27;
    public bool CanChooseControlInput => !_disposed && !OlderControlDevice && ControlInputTarget is not null;
    public ControlInputModeOption SelectedControlInputMode
    {
        get
        {
            var mode = OlderControlDevice ? ControlInputMode.Auto : ControlInputModeFor(ControlInputTarget);
            return ControlInputModes.First(option => option.Mode == mode);
        }
        set
        {
            if (_disposed || OlderControlDevice || ControlInputTarget is not { } target ||
                Application.Current is not App app || !ControlInputModes.Contains(value)) return;
            var previous = ControlInputModeFor(target);
            if (value.Mode == previous) return;
            var key = AppleDeviceIdentity.Key(target);
            var choices = app.UpdateSettings.ControlInputModes;
            if (value.Mode == ControlInputMode.Auto) choices.Remove(key);
            else choices[key] = value.Mode;
            _inputModeSaveErrorDevice = null;
            if (!app.SaveUpdateSettings())
            {
                if (previous == ControlInputMode.Auto) choices.Remove(key);
                else choices[key] = previous;
                _inputModeSaveErrorDevice = target;
            }
            NotifyControlInputModeChanged();
        }
    }

    public string ControlInputError => AppleDeviceIdentity.Matches(_inputModeSaveErrorDevice, ControlInputTarget)
        ? LocalizationService.Get("SetupSaveFailed") : string.Empty;

    public string ControlInputHint => CanChooseControlInput ? SelectedControlInputMode.Hint : string.Empty;
    public string ControlInputScopeDescription => CanChooseControlInput && SelectedDevice is { } device &&
        !ProjectionOwnsControl && SelectedControl is not ({ Enabled: true } or { Starting: true } or { Stopping: true })
            ? LocalizationService.Format("ControlInputSavedFormat", device.DisplayName) : string.Empty;
    public bool ShowControlInputWarning => CanChooseControlInput &&
        SelectedControlInputMode.Mode == ControlInputMode.MediaStream;

    private bool ProjectionOwnsControl => SelectedDevice is { } device &&
        (UsesCoreDeviceProjection(device.Udid) || GetReadyUsbControlBridge(device.Udid)?.AllowsScreenStream == true);

    public bool ControlInputPending => CanChooseControlInput && !ProjectionOwnsControl &&
        SelectedControl is { Enabled: true, Stopping: false } control &&
        AppleDeviceIdentity.Matches(control.AppleUdid, ControlInputTarget) &&
        control.InputMode != SelectedControlInputMode.Mode;

    public string ControlInputStatus
    {
        get
        {
            if (OlderControlDevice) return LocalizationService.Get("ControlInputOlder");
            if (!CanChooseControlInput || SelectedDevice is not { } device) return LocalizationService.Get("ControlInputBind");
            if (ProjectionOwnsControl) return LocalizationService.Get("ControlInputProjection");
            if (SelectedControl is { Starting: true }) return LocalizationService.Get("ControlConnectingChannel");
            if (SelectedControl is { Stopping: true }) return string.Empty;
            var actual = GetReadyUsbControlBridge(device.Udid)?.AuthMode switch
            {
                "direct" => LocalizationService.Get("ControlInputDirect") + " · Universal HID",
                "indigo" => LocalizationService.Get("ControlInputIndigo") + " · Indigo",
                "mediastream" => LocalizationService.Get("ControlInputStream"),
                _ => null
            };
            if (actual is null)
                return SelectedControl is { Enabled: true } ? LocalizationService.Get("ControlReconnectingChannel")
                    : string.Empty;
            return LocalizationService.Format(
                ControlInputPending ? "ControlInputPendingFormat" : "ControlInputCurrentFormat",
                device.DisplayName, actual);
        }
    }

    public RelayCommand ReconnectControlCommand => _reconnectControlCommand ??= new(
        () => _ = ReconnectControlAsync(), CanReconnectControl);

    private bool CanReconnectControl() => ControlInputPending && !IsBusy && !SetupActive &&
        !_nativeKeyboardChanging && SelectedControl is { InputEnabled: true, Starting: false } control &&
        !IsSessionLifecycleOperationInProgress(control.DeviceUdid) && CurrentDeviceSession?.IsStopping != true &&
        GetReadyUsbControlBridge(control.DeviceUdid) is not null && AutomationHumanAllowed(control.DeviceUdid) &&
        IsControlBindingCurrent(control, SelectedDevice,
            control.WirelessEnabled ? ControlStatusMode.Wireless : ControlStatusMode.Usb);

    private async Task ReconnectControlAsync()
    {
        if (!CanReconnectControl() || SelectedDevice is not { } device || SelectedControl is not { } control) return;
        var wireless = control.WirelessEnabled;
        var binding = control.Binding;
        var capture = CurrentDeviceSession?.Handle;
        var requested = SelectedControlInputMode;
        await DisableDeviceControlAsync(device.Udid, wireless);
        // Never restart a different selection, rebound phone or replaced mirror.
        if (_disposed || IsBusy || control.Failed || control.Enabled || control.Stopping || control.Starting ||
            IsSessionLifecycleOperationInProgress(device.Udid) ||
            !ReferenceEquals(device, SelectedDevice) || !ReferenceEquals(control, SelectedControl) ||
            !ReferenceEquals(capture, CurrentDeviceSession?.Handle) || CurrentDeviceSession?.IsStopping == true ||
            requested != SelectedControlInputMode || ProjectionOwnsControl || !AutomationHumanAllowed(device.Udid) ||
            binding?.Matches(_identityResolver.ResolveControlBinding(device,
                wireless ? ReverseControlMode.Wireless : ReverseControlMode.Usb)) != true) return;
        // Reuse the established route's consent, including sessions started
        // automatically with mirroring. Keep the normal error and Retry UI.
        await StartDeviceControlAsync(device.Udid, wireless, reconnect: true);
    }

    private void NotifyControlInputModeChanged()
    {
        OnPropertyChanged(nameof(CanChooseControlInput));
        OnPropertyChanged(nameof(SelectedControlInputMode));
        OnPropertyChanged(nameof(ControlInputHint));
        OnPropertyChanged(nameof(ControlInputScopeDescription));
        OnPropertyChanged(nameof(ShowControlInputWarning));
        OnPropertyChanged(nameof(ControlInputStatus));
        OnPropertyChanged(nameof(ControlInputError));
        OnPropertyChanged(nameof(ControlInputPending));
        _reconnectControlCommand?.NotifyCanExecuteChanged();
    }
}
