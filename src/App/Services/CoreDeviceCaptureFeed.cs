using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.IO;
using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

// Owns the current-user pipes for one native source. Dispose before destroying its handle.
internal sealed class CoreDeviceCaptureFeed : IAsyncDisposable
{
    internal const int VideoFramesBeforeBufferShrink = 30;
    private readonly NativeCore _core;
    private readonly NativeSessionHandle _handle;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _producerLifetime = new();
    private readonly NamedPipeServerStream _pipe;
    private readonly NamedPipeServerStream? _audioPipe;
    private readonly Task _reader;
    private readonly Task _audioReader;
    private readonly Func<CoreDeviceCaptureFeed, Task>? _stopProducer;
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OwnedBridgeProcess? _replay;
    private Task _producerStart = Task.CompletedTask;
    private int _disposed;
    internal string PipeName { get; } = "iPhoneMirror.CoreDevice." + Guid.NewGuid().ToString("N");
    internal string? AudioPipeName { get; }
    internal string? Error { get; private set; }
    internal ulong Frames { get; private set; }
    internal Task Completion => _reader;
    internal Task FirstFrame => _firstFrame.Task;
    internal CancellationToken ProducerCancellation { get; }
    internal bool IsRecovering { get; set; }
    internal CoreDeviceCaptureFeed(NativeCore core, NativeSessionHandle handle,
        Func<CoreDeviceCaptureFeed, Task>? stopProducer, bool separateAudio = false)
    {
        _core = core; _handle = handle; _stopProducer = stopProducer;
        ProducerCancellation = _producerLifetime.Token;
        _pipe = CreatePipe(PipeName, 1024 * 1024);
        if (separateAudio)
        {
            AudioPipeName = PipeName + ".audio";
            try { _audioPipe = CreatePipe(AudioPipeName, 64 * 1024); }
            catch { _pipe.Dispose(); throw; }
        }
        _audioReader = _audioPipe is null ? Task.CompletedTask : Task.Run(() => ReadAsync(_audioPipe, audioOnly: true));
        _reader = Task.Run(() => ReadAsync(_pipe, audioOnly: false));
    }

    private static NamedPipeServerStream CreatePipe(string name, int bufferSize) =>
        new(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, bufferSize, 0);

    internal Task StartProducerAsync(Func<CancellationToken, Task> start, CancellationToken cancellation) =>
        _producerStart = StartAsync(start, cancellation);

    private async Task StartAsync(Func<CancellationToken, Task> start, CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ProducerCancellation, cancellation);
        lifetime.Token.ThrowIfCancellationRequested();
        await start(lifetime.Token);
    }

    internal void StartReplay(string recording, double speed = 1)
    {
        if (!File.Exists(recording)) throw new FileNotFoundException("Choose an RTP recording.", recording);
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe"))
        { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "--replay-media", Path.GetFullPath(recording), "--media-pipe", PipeName,
            "--replay-speed", speed.ToString(System.Globalization.CultureInfo.InvariantCulture) }) info.ArgumentList.Add(arg);
        _replay = OwnedBridgeProcess.Start(info);
        // Drain bounded chunks; raw media and app identities never enter diagnostics.
        _ = DrainAsync(_replay.Output);
        _ = DrainAsync(_replay.Error);
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try { var buffer = new char[4096]; while (await reader.ReadAsync(buffer) != 0) { } }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ReadAsync(NamedPipeServerStream pipe, bool audioOnly)
    {
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            if (!audioOnly) connect.CancelAfter(TimeSpan.FromSeconds(45));
            await pipe.WaitForConnectionAsync(connect.Token);
            var header = new byte[28];
            byte[] videoBuffer = [], audioBuffer = [];
            var smallVideoFrames = 0;
            while (true)
            {
                await pipe.ReadExactlyAsync(header, _stop.Token);
                var kind = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                var w = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
                var h = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
                if (!audioOnly && header.AsSpan(0, 4).SequenceEqual("IMCD"u8) && kind == 3 && w == 0 && h == 0 && length == 0)
                { _core.SetExternalActive(_handle, false); continue; }
                var video = !audioOnly && (kind == 1 || kind is >= 5 and <= 8) && w >= 2 && h >= 2 && w <= 8192 && h <= 8192 &&
                    length == w * (ulong)h + 2 * ((w + 1UL) / 2) * ((h + 1UL) / 2);
                var audio = kind == 2 && w == 48000 && h is 1 or 2 && length > 0 && length <= 192000 && length % (h * 2) == 0;
                if (!header.AsSpan(0, 4).SequenceEqual("IMCD"u8) || (!video && !audio) || length > 64 * 1024 * 1024)
                    throw new InvalidDataException("Invalid decoded media header.");
                var payloadLength = (int)length;
                var data = video ? videoBuffer : audioBuffer;
                if (video)
                {
                    // Wait for a sustained drop to avoid reallocating during size changes.
                    smallVideoFrames = payloadLength <= videoBuffer.Length / 2 ? smallVideoFrames + 1 : 0;
                    if (data.Length < payloadLength || smallVideoFrames == VideoFramesBeforeBufferShrink)
                    {
                        data = videoBuffer = GC.AllocateUninitializedArray<byte>(payloadLength);
                        smallVideoFrames = 0;
                    }
                }
                else if (data.Length < payloadLength)
                {
                    data = audioBuffer = GC.AllocateUninitializedArray<byte>(payloadLength);
                }
                await pipe.ReadExactlyAsync(data.AsMemory(0, payloadLength), _stop.Token);
                _core.PushExternalFrame(_handle, kind, w, h, data, payloadLength);
                if (video)
                {
                    Frames++;
                    _firstFrame.TrySetResult();
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_stop.IsCancellationRequested)
            {
                if (!audioOnly) Error = error.GetType().Name;
                else if (error is not (EndOfStreamException or ObjectDisposedException))
                    DiagnosticLogger.Exception("capture", "coredevice_audio_pipe_failed", error);
            }
        }
        finally
        {
            if (audioOnly) pipe.Dispose();
            else
            {
                // No data from this producer should outlive the video session during recovery.
                _audioPipe?.Dispose();
                await _audioReader;
                if (!_stop.IsCancellationRequested) _core.SetExternalActive(_handle, false);
                _firstFrame.TrySetCanceled();
            }
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync(stopProducer: true);

    internal ValueTask DisposeAfterRecoveryAsync() => DisposeAsync(stopProducer: false);

    private async ValueTask DisposeAsync(bool stopProducer)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await _producerLifetime.CancelAsync();
            try { await _producerStart; }
            catch { /* The startup caller owns the result. */ }
            if (stopProducer && _stopProducer is not null) await _stopProducer(this);
        }
        finally
        {
            // Keep draining until the producer has sent the device stop.
            // Closing the pipe earlier can trigger a competing recovery.
            _stop.Cancel(); _pipe.Dispose();
            try
            {
                if (_replay is not null) await _replay.RetireAsync(TimeSpan.Zero);
            }
            finally
            {
                try { await _reader; }
                finally { _replay?.Dispose(); _stop.Dispose(); _producerLifetime.Dispose(); }
            }
        }
    }
}
