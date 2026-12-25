using System.Diagnostics;
using System.IO;
using System.Text;

namespace IPhoneMirror.App.Services;

// Borrow the capture broker. A volume observer must never claim USB or start reverse control.
internal sealed class UsbVolumeMonitor : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    internal Task Completion { get; }

    internal UsbVolumeMonitor(string udid, Action<int> step, Action<bool> unavailable)
    {
        var token = _stop.Token;
        Completion = Task.Run(() => RunAsync(udid, step, unavailable, token));
    }

    private static async Task RunAsync(string udid, Action<int> step, Action<bool> unavailable,
        CancellationToken token)
    {
        var key = CaptureMuxEndpointLease.KeyFor(udid);
        if (key is null) return;
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var address = Environment.GetEnvironmentVariable(key);
                if (address is not null)
                {
                    try
                    {
                        await ListenAsync(udid, key, address, step, () =>
                        {
                            failures = 0;
                            unavailable(false);
                        }, token);
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        // A session or control handoff may replace the broker.
                        // Never copy child diagnostics or device logs into app logs.
                    }
                }
                if (++failures == 4) unavailable(true);
                await Task.Delay(failures >= 4 ? 10000 : 1000, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private static async Task ListenAsync(string udid, string key, string address,
        Action<int> step, Action ready, CancellationToken token)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        start.ArgumentList.Add("--observe-usb-volume");
        start.ArgumentList.Add(udid);
        start.Environment.Remove("IPHONE_MIRROR_USB_MUX_RESUME");
        start.Environment.Remove("USBMUXD_SOCKET_ADDRESS");
        start.Environment[key] = address;
        token.ThrowIfCancellationRequested();
        using var child = OwnedBridgeProcess.Start(start);
        var errors = child.Error.BaseStream.CopyToAsync(Stream.Null);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        async Task ReadAsync()
        {
            var listening = false;
            while (await child.Output.ReadLineAsync() is { } line && !lifetime.IsCancellationRequested)
            {
                if (!listening && line == "IM_VOLUME_READY")
                {
                    lifetime.CancelAfter(Timeout.Infinite);
                    listening = true;
                    ready();
                }
                else if (listening && line is "IM_VOLUME_UP" or "IM_VOLUME_DOWN")
                    step(line == "IM_VOLUME_UP" ? 1 : -1);
            }
        }
        var reader = ReadAsync();
        try
        {
            while (!lifetime.IsCancellationRequested && !reader.IsCompleted &&
                   Environment.GetEnvironmentVariable(key) == address)
                await Task.WhenAny(reader, Task.Delay(500, lifetime.Token));
        }
        finally
        {
            lifetime.Cancel();
            child.Input.Close();
            await child.RetireAsync(TimeSpan.FromSeconds(2));
            await Task.WhenAll(reader, errors);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
