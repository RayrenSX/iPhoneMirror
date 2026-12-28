using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal bool CanSendWorkflowKey(DirectKeyboardRoute route) =>
        route.Transport != "BluetoothDirect" || _bluetoothControl.IsKeyboardReady;

    internal bool CanSendWorkflowBluetoothShortcut(bool navigation, bool keyboard) =>
        _bluetoothControl.CanSendWorkflowShortcut(navigation, keyboard);

    internal WorkflowCommand? CaptureWorkflowAppCommand(DeviceViewModel device, WorkflowStep step, Func<bool> guard)
    {
        if (GetReadyDeviceHubBridge(device) is not { } bridge) return null;
        var generation = bridge.InputGeneration;
        bool Current() => guard() && generation == bridge.InputGeneration &&
            ReferenceEquals(GetReadyDeviceHubBridge(device), bridge);
        return new(Current, async token =>
        {
            var action = step.Action == WorkflowAction.Launch ? "launch" : "close_app";
            var result = await bridge.DeviceHubAsync(action, new { bundleId = step.Value }, Current, token);
            if (action == "close_app" && (!result.TryGetProperty("status", out var status) ||
                status.GetString() is not ("signal-sent" or "not-running"))) return false;
            return true;
        });
    }

    internal async Task<WorkflowInstalledApp[]> GetWorkflowAppsAsync(DeviceViewModel device, CancellationToken token)
    {
        if (!IsDeviceHubReady(device)) throw new InvalidOperationException(LocalizationService.Get("MappingControlNotReady"));
        var result = await DeviceHubUiAsync(device, "apps", null, token);
        return result.GetProperty("apps").EnumerateArray().Select(app =>
        {
            var id = app.TryGetProperty("bundleId", out var bundle) ? bundle.GetString() ?? "" : "";
            var name = app.TryGetProperty("name", out var title) ? title.GetString() : null;
            return new WorkflowInstalledApp(id, string.IsNullOrWhiteSpace(name) ? id : name);
        }).Where(app => new WorkflowStep(WorkflowAction.Launch, app.Id).Valid)
            .OrderBy(app => app.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
