using System.Windows;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim _automationManagementGate = new(1, 1);

    internal async Task StartAutomationBackgroundAsync()
    {
        if (_shutdownStarted || Application.Current is not App app) return;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Hide();
        _viewModel.EnterAutomationBackground();
        StartInTray();
        await StartAutomationOnStartupAsync();
        if (!AutomationRunning)
        {
            var settings = AutomationConfiguration;
            settings.Enabled = true;
            await ConfigureAutomationAsync(settings, save: false);
        }
    }

    private async Task<object> ManageAutomationAsync(string action, string? id, bool enableControl, CancellationToken cancellation)
    {
        var operation = await Dispatcher.InvokeAsync(() => ManageAutomationUiAsync(action, id, enableControl, cancellation),
            System.Windows.Threading.DispatcherPriority.Normal, cancellation);
        return await operation;
    }

    private async Task<object> ManageAutomationUiAsync(string action, string? id, bool enableControl, CancellationToken cancellation)
    {
        if (action == "status") return new { managementVersion = 1, background = _viewModel.IsAutomationBackground,
            mainWindowVisible = IsVisible, apiRunning = AutomationRunning, independentWindowOpen = _secondaryMirrors.HasAnyOpen };
        if (!await _automationManagementGate.WaitAsync(0, cancellation))
            throw new AutomationException("MANAGEMENT_BUSY", "Another device preparation is active.");
        try
        {
            var device = _viewModel.Devices.FirstOrDefault(d => AutomationDeviceId.Encode(d.Udid) == id)
                ?? throw new AutomationException("DEVICE_NOT_FOUND", "Select a device returned by list_devices.", 404);
            var physical = _viewModel.AutomationPhysicalId(device.Udid);
            object RecordingStatus() => new { recording = _viewModel.IsRecordingSource(device.Udid),
                pendingSave = _viewModel.PendingRecordingFor(device.Udid) is not null };
            if (action == "recording/status") return RecordingStatus();
            cancellation.ThrowIfCancellationRequested();
            using var reservation = _viewModel.AutomationOwnership.ReserveManagement(physical);
            if (action == "recording/start")
            {
                if (!_viewModel.IsRecordingSource(device.Udid))
                {
                    var result = await _viewModel.StartShortcutRecordingAsync(device.Udid);
                    if (!result.Success) throw new AutomationException("DEVICE_NOT_READY", result.Message);
                }
                return RecordingStatus();
            }
            if (action == "recording/stop")
            {
                if (_viewModel.IsRecordingSource(device.Udid)) await _viewModel.StopRecordingAsync(device.Udid);
                return RecordingStatus();
            }
            if (action is "capture/stop" or "control/stop")
            {
                if (action == "capture/stop")
                    await _viewModel.StopDeviceSessionAsync(device.Udid, pauseWireless: true);
                else await _viewModel.StopAutomationControlAsync(device.Udid);
                var updated = await ((IAutomationBackend)_viewModel).ResolveAsync(id!, cancellation);
                return new { capturing = updated.Device.Capturing, controlAvailable = updated.Device.ControlAvailable };
            }
            if (action == "window")
            {
                var result = await _secondaryMirrors.ShowAsync(device, cancellation);
                if (!result.Success) throw new AutomationException("DEVICE_NOT_READY", result.Message);
                return new { opened = _secondaryMirrors.IsOpen(device), mainWindowVisible = IsVisible };
            }
            var started = await _viewModel.StartBackgroundSessionAsync(device, cancellation);
            if (!started.Success) throw new AutomationException("DEVICE_NOT_READY", started.Message);
            var backend = (IAutomationBackend)_viewModel;
            var target = await backend.ResolveAsync(id!, cancellation);
            if (enableControl && !target.Device.ControlAvailable)
                await _viewModel.StartAutomationControlAsync(device.Udid, device.IsWireless, cancellation);
            target = await backend.ResolveAsync(id!, cancellation);
            return new { capturing = target.Device.Capturing, controlAvailable = target.Device.ControlAvailable,
                mainWindowVisible = IsVisible,
                actionRequired = enableControl && !target.Device.ControlAvailable
                    ? "Check device binding, unlock/trust, Developer Mode and matching DDI in Mirract diagnostics." : null };
        }
        finally { _automationManagementGate.Release(); }
    }
}
