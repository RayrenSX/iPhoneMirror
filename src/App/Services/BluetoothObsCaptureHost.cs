using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading.Channels;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32;

namespace IPhoneMirror.App.Services;

internal static class BluetoothObsCaptureHost
{
    internal const string Argument = "--bluetooth-obs-capture";
    internal const string PipePrefix = "Mirract.BluetoothObs.";
    internal const int MaxPacketBytes = 4096;
    private const string TraceName = "Mirract-BluetoothObs";
    private const string BluetoothParameters = @"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters";
    private static readonly Guid Provider = new("8A1F9517-3A8C-4A9E-A018-4F17A200F277");

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                args.Length != 3 || !Guid.TryParseExact(args[1], "N", out var pipeId) ||
                args[2].Length != 12 || !args[2].All(Uri.IsHexDigit))
                return 2;

            var address = Convert.FromHexString(args[2]);
            Array.Reverse(address);
            using var pipe = new NamedPipeClientStream(".", PipePrefix + pipeId.ToString("N"),
                PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(startup.Token);
            // An elevated token can have Administrators as its default owner.
            // Compare the pipe owner to its actual user SID, not its token owner.
            if (!Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User))
                return 2;
            // Only one process owns the trace and the temporary registry values.
            using var mutex = new Semaphore(1, 1, @"Global\Mirract.BluetoothObs.Parameters");
            if (!mutex.WaitOne(0))
            {
                await pipe.WriteAsync(new byte[] { 0 }, startup.Token);
                return 3;
            }
            try { await CaptureAsync(pipe, address); }
            finally { mutex.Release(); }
            return 0;
        }
        catch (Exception error)
        {
            DiagnosticLogger.Exception("bluetooth_obs", "capture_host_failed", error);
            return 1;
        }
    }

    private static async Task CaptureAsync(NamedPipeClientStream pipe, byte[] address)
    {
        using var settings = new FullPacketTracing();
        using var trace = new TraceEventSession(TraceName, TraceEventSessionOptions.NoRestartOnCreate)
        {
            StopOnDispose = true,
            BufferQuantumKB = 16,
            BufferSizeMB = 4,
        };
        trace.EnableProvider(Provider, TraceEventLevel.Informational, 0x8000000000000000);
        using var source = trace.Source;
        using var stop = new CancellationTokenSource();
        var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        var parser = new BluetoothA2dpSbcReceiver(address, packet => packets.Writer.TryWrite(packet));
        source.AllEvents += record =>
        {
            if (record.ProviderGuid == Provider && (int)record.ID == 402)
                parser.Read(record.EventData());
        };
        await pipe.WriteAsync(new byte[] { 1 });
        var capture = Task.Run(() => source.Process());
        var writer = WritePacketsAsync(pipe, packets.Reader, stop.Token);
        var parentClosed = pipe.ReadAsync(new byte[1], stop.Token).AsTask();
        var flush = FlushAsync(trace, stop.Token);
        try
        {
            await await Task.WhenAny(capture, writer, parentClosed, flush);
        }
        finally
        {
            await stop.CancelAsync();
            try { await flush; }
            catch (OperationCanceledException) { }
            finally
            {
                try { trace.Stop(); }
                finally
                {
                    try { await Task.WhenAll(writer, parentClosed, capture); }
                    catch (Exception error) when (error is OperationCanceledException or IOException) { }
                }
            }
        }
    }

    private static async Task WritePacketsAsync(Stream pipe, ChannelReader<byte[]> packets, CancellationToken token)
    {
        byte[] header = new byte[sizeof(ushort)];
        await foreach (var packet in packets.ReadAllAsync(token))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(header, checked((ushort)packet.Length));
            await pipe.WriteAsync(header, token);
            await pipe.WriteAsync(packet, token);
        }
    }

    private static async Task FlushAsync(TraceEventSession trace, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(token))
            trace.Flush();
    }

    private sealed class FullPacketTracing : IDisposable
    {
        private readonly RegistryKey _key = Registry.LocalMachine.OpenSubKey(BluetoothParameters, writable: true)
            ?? throw new InvalidOperationException("Bluetooth tracing parameters are unavailable.");
        private readonly List<(string Name, object? Value, RegistryValueKind Kind)> _saved = [];

        internal FullPacketTracing()
        {
            try
            {
                Set("MaxEtwBytes", 1024);
                Set("EtwDropLargeEvents", 0);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Set(string name, int value)
        {
            var old = _key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            _saved.Add((name, old, old is null ? RegistryValueKind.None : _key.GetValueKind(name)));
            _key.SetValue(name, value, RegistryValueKind.DWord);
        }

        public void Dispose()
        {
            using (_key)
            {
                foreach (var (name, value, kind) in _saved)
                {
                    try
                    {
                        if (value is null) _key.DeleteValue(name, throwOnMissingValue: false);
                        else _key.SetValue(name, value, kind);
                    }
                    catch (Exception error)
                    {
                        DiagnosticLogger.Exception("bluetooth_obs", "restore_trace_setting_failed", error);
                    }
                }
            }
        }
    }
}
