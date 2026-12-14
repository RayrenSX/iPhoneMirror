using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace IPhoneMirror.App.Services;

internal sealed record UsbBatterySample(int? Percent, bool? Charging, double? Celsius)
{
    internal static UsbBatterySample? Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.GetProperty("event").GetString() != "usb_health") return null;
        var percent = root.GetProperty("percent").Deserialize<int?>();
        var charging = root.GetProperty("charging").Deserialize<bool?>();
        var degrees = root.GetProperty("celsius").Deserialize<double?>();
        if (percent is < 0 or > 100) percent = null;
        if (degrees is <= 0 or >= 100) degrees = null;
        return percent is null && degrees is null ? null : new(percent, charging, degrees);
    }

    internal static async Task<UsbBatterySample?> ReadAsync(string udid, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(16));
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(path)!,
            };
            start.ArgumentList.Add("--usb-health");
            start.Environment.Remove("IPHONE_MIRROR_USB_MUX_RESUME");
            start.Environment.Remove("USBMUXD_SOCKET_ADDRESS");
            timeout.Token.ThrowIfCancellationRequested();
            using var process = OwnedBridgeProcess.Start(start);
            var output = process.Output.ReadToEndAsync(timeout.Token);
            var errors = process.Error.ReadToEndAsync(timeout.Token);
            await process.Input.WriteLineAsync(JsonSerializer.Serialize(new { udid }));
            process.Input.Close();
            await process.Process.WaitForExitAsync(timeout.Token);
            var text = await output;
            _ = await errors;
            return process.Process.ExitCode == 0 ? Parse(text) : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error)
        {
            DiagnosticLogger.ExceptionOnce("usb-health", "devices", "usb_health_unavailable", error);
            return null;
        }
    }
}

internal sealed class UsbBatteryAlerts
{
    internal int Low { get; private set; }
    internal int Hot { get; private set; }

    // Keep a small recovery band so a fluctuating reading doesn't repeatedly notify.
    internal bool Observe(UsbBatterySample sample)
    {
        var previousLow = Low;
        var previousHot = Hot;
        if (sample.Charging == true) Low = 0;
        else if (sample.Percent is { } level)
            Low = level <= 10 || Low == 2 && level < 13 ? 2 :
                  level <= 20 || Low > 0 && level < 23 ? 1 : 0;
        if (sample.Celsius is { } degrees)
            Hot = degrees >= 45 || Hot == 2 && degrees > 43 ? 2 :
                  degrees >= 40 || Hot > 0 && degrees > 38 ? 1 : 0;
        return Low > previousLow || Hot > previousHot;
    }
}
