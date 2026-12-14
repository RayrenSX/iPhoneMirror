using System.Windows;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    public string ClipboardTarget
    {
        get
        {
            if (SelectedDevice is not { } device) return LocalizationService.Get("ControlCapabilitiesSelectDevice");
            var bridge = GetReadyUsbControlBridge(device.Udid);
            var mode = bridge?.SupportsAutomationClipboard == true &&
                SelectedControl is { Starting: false, Stopping: false } control
                    ? ReferenceEquals(control.WiredBridge, bridge) ? "USB" : LocalizationService.Get("ShortcutSettingsWirelessControl")
                    : LocalizationService.Get("ClipboardRouteRequired");
            return $"{device.DisplayName}  ·  {mode}";
        }
    }

    private string _clipboardMessage = "";
    public string ClipboardMessage
    {
        get => _clipboardMessage;
        internal set => Set(ref _clipboardMessage, value);
    }

    internal int ClipboardSelectionVersion { get; private set; }
    private void ResetClipboardTarget()
    {
        ClipboardSelectionVersion++;
        ClipboardMessage = "";
        OnPropertyChanged(nameof(ClipboardTarget));
    }

    private bool _canTransferClipboard = true;
    public bool CanTransferClipboard
    {
        get => _canTransferClipboard;
        internal set
        {
            _canTransferClipboard = value;
            OnPropertyChanged(nameof(CanTransferClipboard));
        }
    }

    public bool AutoSyncDeviceClipboard
    {
        get => (Application.Current as App)?.UpdateSettings.AutoSyncDeviceClipboard ?? true;
        set
        {
            if (value == AutoSyncDeviceClipboard || Application.Current is not App app) return;
            if (app.TrySetUpdatePreference(s => s.AutoSyncDeviceClipboard, (s, enabled) => s.AutoSyncDeviceClipboard = enabled, value))
            {
                ClipboardSync.SetAutomaticSyncEnabled(value);
                OnPropertyChanged(nameof(AutoSyncDeviceClipboard));
                return;
            }

            AddUiLog(LocalizationService.Get("SetupSaveFailed"));
            _ = app.Dispatcher.InvokeAsync(() => OnPropertyChanged(nameof(AutoSyncDeviceClipboard)));
        }
    }

    private async Task ReadDeviceClipboardForShortcutAsync(string device, UsbTouchBridgeHost bridge,
        Func<bool> routeCurrent, Func<bool>? canSend)
    {
        bool CanSend() => routeCurrent() && canSend?.Invoke() != false;
        if (AutoSyncDeviceClipboard)
        {
            await bridge.SendReadClipboardAsync(canSend: CanSend);
            return;
        }

        if (!CanSend()) return;
        var snapshot = ClipboardSync.CaptureSequence();
        var text = await bridge.AutomationClipboardAsync("read_clipboard", null, CanSend, _shutdownCancellation.Token);
        if (routeCurrent()) HandleClipboardTextFromDevice(device, bridge, text, snapshot, selectedOnly: true);
    }
}
