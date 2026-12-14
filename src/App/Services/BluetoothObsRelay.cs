using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using IPhoneMirror.Shared.Security;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace IPhoneMirror.App.Services;

internal sealed class BluetoothObsRelay : IAsyncDisposable
{
    internal const string Input = "tcp://127.0.0.1:48744";
    private const int Port = 48744;
    private readonly CancellationTokenSource _stop = new();
    private readonly TcpListener _listener = new(IPAddress.Loopback, Port);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _worker;

    internal Task Ready => _ready.Task;
    internal Task Completion => _worker ?? Task.CompletedTask;

    internal void Start(string phoneName) => _worker = Task.Run(() => RunAsync(phoneName, _stop.Token));

    private async Task RunAsync(string phoneName, CancellationToken token)
    {
        try
        {
            var ffmpeg = HlsMediaPlaybackBridge.FindBundledFfmpeg()
                ?? throw new BluetoothObsException("BluetoothObsFfmpegMissing");
            var (id, address) = await FindPhoneAsync(phoneName, token);
            try { _listener.Start(1); }
            catch (SocketException error) { throw new BluetoothObsException("BluetoothObsPortBusy", error); }

            var pipeId = Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(BluetoothObsCaptureHost.PipePrefix + pipeId,
                PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(45));
            using var host = LaunchCaptureHost(pipeId, address);
            using var hostExit = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            host.EnableRaisingEvents = true;
            host.Exited += (_, _) => TryCancel(hostExit);
            if (host.HasExited) TryCancel(hostExit);
            try
            {
                await pipe.WaitForConnectionAsync(hostExit.Token);
                var ready = new byte[1];
                await pipe.ReadExactlyAsync(ready, hostExit.Token);
                if (ready[0] != 1) throw new BluetoothObsException("BluetoothObsCaptureFailed");
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                    error is OperationCanceledException or EndOfStreamException)
            {
                throw new BluetoothObsException("BluetoothObsCaptureFailed", error);
            }

            using var bluetooth = AudioPlaybackConnection.TryCreateFromId(id)
                ?? throw new BluetoothObsException("BluetoothObsPairingRequired");
            await bluetooth.StartAsync().AsTask(startup.Token);
            var opened = await bluetooth.OpenAsync().AsTask(startup.Token);
            if (opened.Status != AudioPlaybackConnectionOpenResultStatus.Success)
                throw new BluetoothObsException("BluetoothObsConnectFailed");

            using var running = CancellationTokenSource.CreateLinkedTokenSource(token);
            bluetooth.StateChanged += (_, _) =>
            {
                if (bluetooth.State == AudioPlaybackConnectionState.Closed)
                    TryCancel(running);
            };
            if (bluetooth.State == AudioPlaybackConnectionState.Closed)
                throw new BluetoothObsException("BluetoothObsConnectFailed");
            _ready.TrySetResult();

            var packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var capture = ReadPacketsAsync(pipe, packets.Writer, running.Token);
            var serve = ServeAsync(ffmpeg, packets.Reader, running.Token);
            try
            {
                var ended = await Task.WhenAny(capture, serve);
                await ended;
                if (!token.IsCancellationRequested)
                    throw new BluetoothObsException("BluetoothObsConnectFailed");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new BluetoothObsException("BluetoothObsConnectFailed");
            }
            finally
            {
                await running.CancelAsync();
                try { await Task.WhenAll(capture, serve); }
                catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
            }
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            throw;
        }
        finally { _listener.Stop(); }
    }

    private static async Task<(string Id, string Address)> FindPhoneAsync(string phoneName, CancellationToken token)
    {
        static string Normalize(string name) => name.Replace('‘', '\'').Replace('’', '\'').Trim();

        const string addressProperty = "System.Devices.Aep.DeviceAddress";
        var classic = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            [addressProperty], DeviceInformationKind.AssociationEndpoint).AsTask(token);
        var sources = await DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector()).AsTask(token);
        var name = Normalize(phoneName);
        var endpoints = sources.Where(device => string.Equals(Normalize(device.Name), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        var addresses = classic
            .Where(device => string.Equals(Normalize(device.Name), name, StringComparison.OrdinalIgnoreCase))
            .Select(device => device.Properties.TryGetValue(addressProperty, out var value) ? value as string : null)
            .OfType<string>()
            .Select(value => value.Replace(":", "").Replace("-", ""))
            .Where(value => value.Length == 12 && value.All(Uri.IsHexDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (endpoints.Length != 1 || addresses.Length != 1)
            throw new BluetoothObsException("BluetoothObsPairingRequired");
        return (endpoints[0].Id, addresses[0]);
    }

    private static Process LaunchCaptureHost(string pipeId, string address)
    {
        var executable = Environment.ProcessPath
            ?? throw new BluetoothObsException("BluetoothObsCaptureFailed");
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add(BluetoothObsCaptureHost.Argument);
        start.ArgumentList.Add(pipeId);
        start.ArgumentList.Add(address);
        try
        {
            using var elevationLock = ElevationPathLock.Acquire(executable);
            return Process.Start(start) ?? throw new BluetoothObsException("BluetoothObsCaptureFailed");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new BluetoothObsException("BluetoothObsElevationCanceled", error);
        }
    }

    private static async Task ReadPacketsAsync(Stream stream, ChannelWriter<byte[]> packets, CancellationToken token)
    {
        byte[] header = new byte[sizeof(ushort)];
        while (!token.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(header, token);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
            if (length is < 4 or > BluetoothObsCaptureHost.MaxPacketBytes)
                throw new IOException("Invalid Bluetooth audio packet size.");
            var packet = new byte[length];
            await stream.ReadExactlyAsync(packet, token);
            packets.TryWrite(packet);
        }
    }

    private async Task ServeAsync(string ffmpeg, ChannelReader<byte[]> packets, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(token);
            while (packets.TryRead(out _)) { }
            client.NoDelay = true;
            try { await StreamToObsAsync(ffmpeg, client.GetStream(), packets, token); }
            catch (Exception error) when (!token.IsCancellationRequested && error is IOException or SocketException)
            {
                // OBS can recreate the source or change scenes. The Bluetooth connection stays open.
            }
        }
    }

    private static async Task StreamToObsAsync(string path, Stream target, ChannelReader<byte[]> packets, CancellationToken token)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "error",
                     "-f", "sbc", "-probesize", "32", "-analyzeduration", "1", "-max_probe_packets", "1",
                     "-blocksize", "595", "-i", "pipe:0", "-map", "0:a:0",
                     "-c:a", "pcm_s16le", "-flush_packets", "1", "-f", "nut", "pipe:1" })
            start.ArgumentList.Add(argument);
        using var decoder = Process.Start(start) ?? throw new BluetoothObsException("BluetoothObsFfmpegMissing");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var errors = decoder.StandardError.ReadToEndAsync();
        var output = decoder.StandardOutput.BaseStream.CopyToAsync(target, stop.Token);
        var input = FeedDecoderAsync(decoder.StandardInput.BaseStream, packets, stop.Token);
        var disconnected = WaitForObsDisconnectAsync(target, stop.Token);
        var exited = decoder.WaitForExitAsync(stop.Token);
        try
        {
            var first = await Task.WhenAny(output, input, disconnected, exited);
            await first;
            if (!token.IsCancellationRequested && (first == exited || decoder.HasExited))
            {
                var detail = await errors;
                DiagnosticLogger.Info("bluetooth_obs", "decoder_exit", ("detail", detail));
                throw new BluetoothObsException("BluetoothObsDecodeFailed");
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { if (!decoder.HasExited) decoder.Kill(); }
            catch (InvalidOperationException) { }
            try { await Task.WhenAll(output, input, disconnected, exited, errors); }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
        }
    }

    private static async Task WaitForObsDisconnectAsync(Stream stream, CancellationToken token)
    {
        // OBS reads this one-way stream and never sends any bytes.
        if (await stream.ReadAsync(new byte[1], token) != 0)
            throw new IOException("Unexpected input on the OBS audio connection.");
    }

    private static async Task FeedDecoderAsync(Stream destination, ChannelReader<byte[]> packets, CancellationToken token)
    {
        // Smooth ETW's delivery bursts while keeping playback close to live. The
        // sample count comes from the SBC header, including mono and 48 kHz streams.
        var timer = Stopwatch.StartNew();
        double due = .30;
        await foreach (var packet in packets.ReadAllAsync(token))
        {
            var now = timer.Elapsed.TotalSeconds;
            if (now - due > .30) due = now + .12;
            var delay = due - now;
            if (delay > .001) await Task.Delay(TimeSpan.FromSeconds(delay), token);
            await destination.WriteAsync(packet, token);
            due += BluetoothA2dpSbcReceiver.GetDuration(packet);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await Completion; }
        catch { /* Completion is observed by the view model. */ }
        _stop.Dispose();
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}

internal sealed class BluetoothObsException(string key, Exception? inner = null) : Exception(key, inner)
{
    internal string ResourceKey { get; } = key;
}
