using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal async Task StopAutomationControlAsync(string source)
    {
        var control = FindControl(source);
        if (control?.WiredEnabled == true) await DisableDeviceControlAsync(source, false);
        if (control?.WirelessEnabled == true) await DisableDeviceControlAsync(source, true);
        if (IsBluetoothControlTarget(source)) await DisableBluetoothControlAsync();
    }

    internal HashSet<string> AutomationControlStartup { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal async Task StartAutomationControlAsync(string source, bool wireless, CancellationToken cancellation,
        bool allowScreenStream = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!AutomationControlStartup.Add(source)) throw new InvalidOperationException("Control preparation already active.");
        Task? startup = null;
        try
        {
            // The bridge owns its DDI/download/mount deadlines. A shorter
            // API deadline would cancel a healthy first-time preparation.
            startup = StartDeviceControlAsync(source, wireless, allowScreenStream);
            await startup.WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            if (startup is { IsCompleted: false })
                await CancelReverseControlAsync(wireless ? ControlStatusMode.Wireless : ControlStatusMode.Usb, source);
            throw;
        }
        finally { AutomationControlStartup.Remove(source); }
    }
}
