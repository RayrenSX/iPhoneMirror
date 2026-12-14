using System.Runtime.InteropServices;
using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private nint _usbNotifications;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DeviceInterfaceFilter
    {
        public int Size, Type, Reserved;
        public Guid Interface;
        public char Name;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint RegisterDeviceNotificationW(nint window, ref DeviceInterfaceFilter filter, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterDeviceNotification(nint registration);

    private void WatchUsbDevices(nint hwnd)
    {
        var filter = new DeviceInterfaceFilter
        {
            Size = Marshal.SizeOf<DeviceInterfaceFilter>(), Type = 5, // DBT_DEVTYP_DEVICEINTERFACE
            Interface = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED"),
        };
        _usbNotifications = RegisterDeviceNotificationW(hwnd, ref filter, 0);
        if (_usbNotifications == 0) DiagnosticLogger.Info("devices", "usb_registration_failed");
    }

    private void OnUsbDeviceChange(nint change, nint data)
    {
        if (change is not (0x8000 or 0x8004) || data == 0 || _shutdownStarted) return;
        var size = Marshal.ReadInt32(data);
        if (size is <= 28 or > 65536 || Marshal.ReadInt32(data, 4) != 5) return;
        var path = Marshal.PtrToStringUni(data + 28, (size - 28) / 2);
        if (path is not null) _viewModel.UsbChanges.Signal(path, change == 0x8000);
    }

    private void OnUsbBatteryWarning(string message)
    {
        if (_shutdownStarted) return;
        if ((_trayIcon ?? _previewInteractionTrayIcon) is { } tray)
        {
            tray.ShowWarning(message);
            return;
        }
        // Avoid covering the video or stealing keyboard focus during a recording.
        if (!IsActive || StatsPanel.Visibility != Visibility.Visible)
            _ = ShowBackgroundBatteryWarningAsync(message);
    }

    private async Task ShowBackgroundBatteryWarningAsync(string message)
    {
        try
        {
            using var icon = new TrayIconService(() =>
            {
                if (_shutdownStarted) return;
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            });
            icon.ShowWarning(message);
            await Task.Delay(TimeSpan.FromSeconds(15), _compactLaunchCancellation.Token);
        }
        catch (OperationCanceledException) { }
        catch (System.ComponentModel.Win32Exception error)
        {
            DiagnosticLogger.ExceptionOnce("usb-health-tray", "tray", "usb_warning_failed", error);
        }
    }

    private void OnUsbPreviewRequested(DeviceViewModel device, ulong handle)
    {
        // Leave the status poll and re-check ownership before touching the window.
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (_shutdownStarted || IsTrayMode || !IsVisible || _viewModel.IsAutomationBackground ||
                (Application.Current as App)?.LaunchOptions.IsCompactProjection == true ||
                !_viewModel.UsbAutoPreviewEnabled || !DeviceViewModel.UdidEquals(_viewModel.SelectedDevice?.Udid, device.Udid) ||
                _viewModel.GetDeviceSessionHandle(device.Udid) != handle || handle == 0 ||
                _secondaryMirrors.IsOpen(device)) return;
            if (_viewModel.IsBluetoothControlEnabled)
            {
                _viewModel.AddUiLog(LocalizationService.Get("UsbPreviewBluetooth"));
                return;
            }
            try
            {
                var result = await _secondaryMirrors.ShowAsync(device, existingHandle: handle);
                if (!result.Success)
                {
                    _viewModel.AddUiLog(result.Message);
                    return;
                }
                QueueMainPreviewHostSync();
                _secondaryMirrors.UpdateDevice(device, _viewModel.SourceVideoWidth, _viewModel.SourceVideoHeight);
            }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("usb-preview", "preview", "usb_preview_open_failed", error);
                _viewModel.AddUiLog(error.Message);
            }
        });
    }
}
