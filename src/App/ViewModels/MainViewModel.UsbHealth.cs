using System.Diagnostics;
using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    private string? _batteryDevice;
    private bool CanRefreshUsbHealth => _batteryDevice is not null && _batteryRequest is null &&
        !_disposed && !HasSessionLifecycleOperationInProgress;
    private UsbBatterySample? _batterySample;
    private UsbBatteryAlerts _batteryAlerts = new();
    private CancellationTokenSource? _batteryRequest;
    private long? _batteryLastRead;
    internal event Action<string>? UsbBatteryWarning;

    public Visibility UsbHealthSaveErrorVisibility { get; private set; } = Visibility.Collapsed;

    public bool UsbHealthEnabled
    {
        get => Application.Current is App app && app.UpdateSettings.UsbHealthMonitoring;
        set
        {
            if (Application.Current is not App app || UsbHealthEnabled == value) return;
            var saved = app.TrySetUpdatePreference(s => s.UsbHealthMonitoring,
                (s, enabled) => s.UsbHealthMonitoring = enabled, value);
            UsbHealthSaveErrorVisibility = saved ? Visibility.Collapsed : Visibility.Visible;
            OnPropertyChanged(nameof(UsbHealthSaveErrorVisibility));
            OnPropertyChanged();
            RefreshUsbHealth();
            NotifyUsbHealthProperties();
        }
    }

    public Visibility UsbHealthVisibility => _batteryDevice is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UsbHealthReadingVisibility => _batterySample is null ? Visibility.Collapsed : UsbHealthVisibility;
    public Visibility UsbHealthPendingVisibility => _batterySample is null ? UsbHealthVisibility : Visibility.Collapsed;
    public Visibility UsbWarningVisibility => UsbWarningText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    private string ChargingSuffix => _batterySample?.Charging == true ? " · " + LocalizationService.Get("UsbBatteryCharging") : "";
    public string UsbBatteryLevelText => (_batterySample?.Percent is int level
        ? LocalizationService.Format("UsbBatteryLevelFormat", level) : LocalizationService.Get("UsbBatteryUnknown")) + ChargingSuffix;
    public string UsbBatteryTemperatureText => _batterySample?.Celsius is double degrees
        ? LocalizationService.Format("UsbBatteryTempFormat", degrees) : LocalizationService.Get("UsbBatteryTempUnknown");
    public string UsbBatteryLevelValue => _batterySample?.Percent is int level ? $"{level}%" + ChargingSuffix : UsbBatteryLevelText;
    public string UsbBatteryTemperatureValue => _batterySample?.Celsius is double degrees ? $"{degrees:0.#} °C" : UsbBatteryTemperatureText;

    public string UsbHealthText
    {
        get
        {
            if (!UsbHealthEnabled) return LocalizationService.Get("UsbHealthOff");
            if (_batteryDevice is null) return LocalizationService.Get("UsbHealthSelect");
            if (_batterySample is null)
                return LocalizationService.Get(_batteryLastRead is null || _batteryRequest is not null
                    ? "UsbHealthLoading" : "UsbHealthUnavailable");
            return UsbBatteryLevelText + "   |   " + UsbBatteryTemperatureText;
        }
    }

    public string UsbWarningText
    {
        get
        {
            var parts = new List<string>();
            if (_batterySample?.Percent != null && _batteryAlerts.Low > 0)
                parts.Add(LocalizationService.Get(_batteryAlerts.Low == 2 ? "UsbBatteryCritical" : "UsbBatteryLow"));
            if (_batterySample?.Celsius != null && _batteryAlerts.Hot > 0)
                parts.Add(LocalizationService.Get(_batteryAlerts.Hot == 2 ? "UsbBatteryTooHot" : "UsbBatteryHot"));
            return string.Join("  ", parts);
        }
    }

    private void NotifyUsbHealthProperties()
    {
        RefreshUsbHealthCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UsbHealthText));
        OnPropertyChanged(nameof(UsbHealthVisibility));
        OnPropertyChanged(nameof(UsbHealthReadingVisibility));
        OnPropertyChanged(nameof(UsbHealthPendingVisibility));
        OnPropertyChanged(nameof(UsbBatteryLevelText));
        OnPropertyChanged(nameof(UsbBatteryTemperatureText));
        OnPropertyChanged(nameof(UsbBatteryLevelValue));
        OnPropertyChanged(nameof(UsbBatteryTemperatureValue));
        OnPropertyChanged(nameof(UsbWarningText));
        OnPropertyChanged(nameof(UsbWarningVisibility));
    }

    private void RefreshUsbHealth(bool force = false)
    {
        if (_disposed) return;
        var target = UsbHealthEnabled && !IsAutomationBackground && !SetupActive &&
            Application.Current is App { IsUiPreviewMode: false } &&
            SelectedDevice is { } device && IsUsbMirroringDevice(device) &&
            (device.Ready || _sessions.Get(device.Udid)?.HasSession == true) ? device.Udid : null;
        if (!string.Equals(target, _batteryDevice, StringComparison.OrdinalIgnoreCase))
        {
            _batteryRequest?.Cancel();
            _batteryRequest = null;
            _batteryDevice = target;
            _batteryLastRead = null;
            _batterySample = null;
            _batteryAlerts = new();
            NotifyUsbHealthProperties();
        }
        if (target is null || !CanRefreshUsbHealth ||
            !force && _batteryLastRead is long last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromSeconds(60))
            return;
        _batteryRequest = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCancellation.Token);
        NotifyUsbHealthProperties();
        _ = ReadUsbHealthAsync(target, _batteryRequest);
    }

    private async Task ReadUsbHealthAsync(string udid, CancellationTokenSource request)
    {
        using (request)
        {
            var sample = await Task.Run(() => UsbBatterySample.ReadAsync(udid, request.Token));
            if (_disposed || !ReferenceEquals(_batteryRequest, request) || request.IsCancellationRequested) return;
            _batteryRequest = null;
            _batteryLastRead = Stopwatch.GetTimestamp();
            _batterySample = sample;
            var alert = sample is not null && _batteryAlerts.Observe(sample);
            NotifyUsbHealthProperties();
            if (!alert) return;
            var message = UsbHealthText + Environment.NewLine + UsbWarningText;
            AddUiLog(message);
            UsbBatteryWarning?.Invoke(message);
        }
    }
}
