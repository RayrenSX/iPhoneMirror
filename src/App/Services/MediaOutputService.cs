using IPhoneMirror.App.Localization;
using System.Diagnostics;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

internal enum MediaOutputKind
{
    Recording,
    Rtmp,
    Srt,
    Whip,
}

internal sealed record MediaOutputRequest(
    MediaOutputKind Kind,
    string Destination,
    uint Width,
    uint Height,
    int FrameRate,
    int BitrateKbps,
    string Authorization = "",
    string? MicrophoneDevice = null,
    bool FollowPreview = false,
    bool InterpolateStream = false,
    int DeviceAudioOffsetMs = 0)
{
    internal const int MaxAudioOffsetMs = 1000;
    internal const int InterpolatedStreamRate = 90;
    internal int OutputRate => Kind != MediaOutputKind.Recording && InterpolateStream
        ? InterpolatedStreamRate : FrameRate;
}

internal sealed record MediaOutputCapabilities(
    bool FfmpegAvailable,
    bool HasH264Encoder,
    bool HasAacEncoder,
    bool HasOpusEncoder,
    bool HasRtmp,
    bool HasSrt,
    bool HasWhip,
    string PreferredH264Encoder,
    string FfmpegPath,
    string Detail)
{
    internal IReadOnlyList<string> H264EncoderCandidates { get; init; } = [];

    // Audio is optional: the capture pipeline can explicitly pass -an when
    // no PCM packet is available. Keep video-only output available with a
    // minimal FFmpeg build that has H.264 but no AAC/Opus encoder.
    internal bool CanRecord => FfmpegAvailable && HasH264Encoder;

    internal bool Supports(MediaOutputKind kind) => kind switch
    {
        MediaOutputKind.Recording => CanRecord,
        MediaOutputKind.Rtmp => CanRecord && HasRtmp,
        MediaOutputKind.Srt => CanRecord && HasSrt,
        MediaOutputKind.Whip => FfmpegAvailable && HasH264Encoder && HasWhip,
        _ => false,
    };
}

internal sealed class MediaOutputService : IMediaOutputSession
{
    private static readonly TimeSpan StartupObservationWindow =
        TimeSpan.FromMilliseconds(350);
    internal static readonly TimeSpan RecordingFinalizationTimeout =
        TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan StreamShutdownTimeout =
        TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AudioSilenceGrace =
        TimeSpan.FromMilliseconds(100);
    private const uint DefaultAudioSampleRate = 48000;
    private const ushort DefaultAudioChannels = 2;
    private const int MaximumAudioDrainPackets = 512;
    private const int MaximumVideoCatchUpSeconds = 2;
    private readonly Func<ulong, uint, uint, Nv12VideoFrame?> _frameProvider;
    private readonly Func<ulong, uint, uint, Nv12VideoFrame?>? _timedFrameProvider;
    private readonly Func<ulong, ulong, AudioPacket?> _audioProvider;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private CancellationTokenSource? _runCancellation;
    private Process? _process;
    private Task? _runTask;
    private string _lastError = string.Empty;
    private int _lastErrorPriority;

    internal event Action<string, bool>? StatusChanged;
    internal bool IsRunning => _runTask is { IsCompleted: false };
    internal ulong SessionHandle { get; private set; }

    bool IMediaOutputSession.IsRunning => IsRunning;
    ulong IMediaOutputSession.SessionHandle => SessionHandle;
    event Action<string, bool>? IMediaOutputSession.StatusChanged
    {
        add => StatusChanged += value;
        remove => StatusChanged -= value;
    }
    Task IMediaOutputSession.StartAsync(ulong sessionHandle, MediaOutputRequest request,
        MediaOutputCapabilities capabilities, CancellationToken cancellationToken) =>
        StartAsync(sessionHandle, request, capabilities, cancellationToken);
    Task IMediaOutputSession.StopAsync() => StopAsync();

    internal MediaOutputService(Func<ulong, uint, uint, Nv12VideoFrame?> frameProvider,
        Func<ulong, ulong, AudioPacket?> audioProvider,
        Func<ulong, uint, uint, Nv12VideoFrame?>? timedFrameProvider = null)
    {
        _frameProvider = frameProvider;
        _audioProvider = audioProvider;
        _timedFrameProvider = timedFrameProvider;
    }

    internal static async Task<MediaOutputCapabilities> ProbeAsync(
        CancellationToken cancellationToken = default)
    {
        var candidates = await FindFfmpegCandidatesAsync(cancellationToken);
        if (candidates.Count == 0)
            return MissingFfmpegCapabilities();

        Exception? lastError = null;
        MediaOutputCapabilities? best = null;
        foreach (var path in candidates)
        {
            try
            {
                var encoders = await RunProbeAsync(path,
                    ["-hide_banner", "-encoders"], cancellationToken);
                var protocols = await RunProbeAsync(path,
                    ["-hide_banner", "-protocols"], cancellationToken);
                var muxers = await RunProbeAsync(path,
                    ["-hide_banner", "-muxers"], cancellationToken);
                var capabilities = CreateCapabilities(path, encoders, protocols,
                    muxers);
                capabilities = await ResolveWorkingEncoderAsync(capabilities,
                    640, 360, cancellationToken);
                best = SelectBestCapabilities([best, capabilities]);
                if (capabilities.HasH264Encoder && CapabilityScore(capabilities) == 34 &&
                    EncoderPreferenceScore(capabilities.PreferredH264Encoder) == 5)
                    break;
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                lastError = error;
                DiagnosticLogger.Exception("media_output", "capability_probe_failed",
                    error, ("file", Path.GetFileName(path)));
            }
        }

        if (best is not null) return best;

        return new(false, false, false, false, false, false, false, string.Empty,
            candidates[0], lastError?.Message ?? LocalizationService.Get("FfmpegProbeFailed"));
    }

    private static MediaOutputCapabilities MissingFfmpegCapabilities() =>
        new(false, false, false, false, false, false, false, string.Empty,
            string.Empty,
            LocalizationService.Get("FfmpegNotFound"));

    internal static int CapabilityScore(MediaOutputCapabilities capabilities) =>
        (capabilities.HasH264Encoder ? 16 : 0) +
        (capabilities.HasAacEncoder ? 8 : 0) +
        (capabilities.HasOpusEncoder ? 4 : 0) +
        (capabilities.HasRtmp ? 2 : 0) +
        (capabilities.HasSrt ? 2 : 0) +
        (capabilities.HasWhip ? 2 : 0);

    internal static MediaOutputCapabilities? SelectBestCapabilities(
        IEnumerable<MediaOutputCapabilities?> candidates)
    {
        MediaOutputCapabilities? best = null;
        foreach (var candidate in candidates)
        {
            if (candidate is null) continue;
            if (best is null || IsBetterCandidate(candidate, best))
                best = candidate;
        }
        return best;
    }

    private static bool IsBetterCandidate(MediaOutputCapabilities candidate,
        MediaOutputCapabilities current)
    {
        // H.264 is the hard requirement for every output mode. A build with
        // many protocols but no H.264 must never displace a usable encoder.
        if (candidate.HasH264Encoder != current.HasH264Encoder)
            return candidate.HasH264Encoder;
        if (candidate.FfmpegAvailable != current.FfmpegAvailable)
            return candidate.FfmpegAvailable;
        var candidateScore = CapabilityScore(candidate);
        var currentScore = CapabilityScore(current);
        if (candidateScore != currentScore)
            return candidateScore > currentScore;
        return EncoderPreferenceScore(candidate.PreferredH264Encoder) >
            EncoderPreferenceScore(current.PreferredH264Encoder);
    }

    private static int EncoderPreferenceScore(string encoder)
    {
        if (encoder.Equals("h264_nvenc", StringComparison.OrdinalIgnoreCase)) return 5;
        if (encoder.Equals("h264_amf", StringComparison.OrdinalIgnoreCase)) return 4;
        if (encoder.Equals("h264_qsv", StringComparison.OrdinalIgnoreCase)) return 3;
        if (encoder.Equals("h264_mf", StringComparison.OrdinalIgnoreCase)) return 2;
        if (encoder.Equals("libx264", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    internal async Task StartAsync(ulong sessionHandle, MediaOutputRequest request,
        MediaOutputCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(sessionHandle);
        Validate(request, capabilities);
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (IsRunning) throw new InvalidOperationException(LocalizationService.Get("MediaOutputAlreadyRunning"));
            capabilities = await ResolveWorkingEncoderAsync(capabilities,
                request.Width, request.Height, cancellationToken);
            if (!capabilities.HasH264Encoder)
                throw new InvalidOperationException(
                    LocalizationService.Get("FfmpegEncoderSizeUnsupported"));
            _lastError = string.Empty;
            _lastErrorPriority = 0;
            var firstAudio = await TryWaitForAudioAsync(sessionHandle, cancellationToken);
            string? recordingStagingPath = null;
            var processRequest = request;
            if (request.Kind == MediaOutputKind.Recording)
            {
                recordingStagingPath = PendingRecordingStore.PrepareStagingPath(
                    request.Destination);
                processRequest = request with { Destination = recordingStagingPath };
            }
            var includeAudio = request.Kind == MediaOutputKind.Whip
                ? capabilities.HasOpusEncoder
                : capabilities.HasAacEncoder;
            var audioSampleRate = firstAudio?.SampleRate ?? DefaultAudioSampleRate;
            var audioChannels = firstAudio?.Channels ?? DefaultAudioChannels;
            var audioPipeName = includeAudio
                ? $"iphoneMirror-audio-{Environment.ProcessId}-{Guid.NewGuid():N}"
                : null;
            NamedPipeServerStream? audioPipe = null;
            Process? process = null;
            NativeCore.PreviewRecording? preview = null;
            var encoderProgress = request.FollowPreview ? new PreviewEncoderProgress() : null;
            try
            {
                if (request.FollowPreview)
                    preview = NativeCore.PreviewRecording.Open(sessionHandle, request.Width, request.Height)
                        ?? throw new InvalidOperationException(LocalizationService.Get("PreviewRecordingUnavailable"));
                audioPipe = audioPipeName is null ? null : new NamedPipeServerStream(
                    audioPipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 64 * 1024, 64 * 1024);
                process = CreateProcess(capabilities.FfmpegPath,
                    BuildArguments(processRequest, capabilities,
                        audioPipeName is null ? null : $@"\\.\pipe\{audioPipeName}",
                        audioSampleRate,
                        audioChannels,
                        includeAudio: includeAudio));
                process.ErrorDataReceived += (_, args) =>
                {
                    if (string.IsNullOrWhiteSpace(args.Data) || encoderProgress?.Observe(args.Data) == true) return;
                    var (priority, message) = DescribeOutputError(args.Data);
                    if (priority < _lastErrorPriority) return;
                    _lastErrorPriority = priority;
                    var token = NormalizeWhipToken(request.Authorization);
                    if (token.Length > 0)
                        message = message.Replace(token, "<redacted>", StringComparison.Ordinal);
                    _lastError = AppLog.Sanitize(message);
                };
                if (!process.Start())
                    throw new InvalidOperationException(LocalizationService.Get("FfmpegStartFailed"));
                process.BeginErrorReadLine();
                using var pipeTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
                pipeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var pipeConnection = audioPipe?.WaitForConnectionAsync(pipeTimeout.Token);
                await ObserveStartupAsync(process, cancellationToken);
                if (pipeConnection is not null)
                {
                    var processExit = process.WaitForExitAsync(cancellationToken);
                    var completed = await Task.WhenAny(pipeConnection, processExit);
                    if (completed == processExit)
                    {
                        await processExit;
                        await ThrowStartupExitAsync(process, cancellationToken);
                    }

                    try { await pipeConnection; }
                    catch (OperationCanceledException)
                        when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            LocalizationService.Get("FfmpegAudioInputTimeout"));
                    }
                }

                var runCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var activeProcess = process;
                var activeAudioPipe = audioPipe;
                var activeRecordingStagingPath = recordingStagingPath;
                var activePreview = preview;
                _process = activeProcess;
                SessionHandle = sessionHandle;
                _runCancellation = runCancellation;
                _runTask = Task.Run(() => PumpAsync(activeProcess,
                    activeAudioPipe, sessionHandle, request, firstAudio,
                    audioSampleRate, audioChannels, activeRecordingStagingPath,
                    activePreview, encoderProgress, runCancellation.Token),
                    CancellationToken.None);
                process = null;
                audioPipe = null;
                recordingStagingPath = null;
                preview = null;
                StatusChanged?.Invoke(request.Kind == MediaOutputKind.Recording
                    ? "Recording" : "Live", false);
            }
            catch (Exception error)
            {
                DiagnosticLogger.Exception("media_output", "start_failed", error,
                    ("kind", request.Kind));
                throw;
            }
            finally
            {
                if (process is not null) await DisposeFailedStartAsync(process);
                audioPipe?.Dispose();
                preview?.Dispose();
                if (recordingStagingPath is not null)
                    TryDeleteFile(recordingStagingPath);
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    internal async Task StopAsync()
    {
        Task? task;
        await _lifecycleGate.WaitAsync();
        try
        {
            _runCancellation?.Cancel();
            task = _runTask;
        }
        finally { _lifecycleGate.Release(); }
        if (task is not null)
        {
            try { await task; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task PumpAsync(Process process, NamedPipeServerStream? audioPipe,
        ulong sessionHandle, MediaOutputRequest request, AudioPacket? firstAudio,
        uint audioSampleRate, ushort audioChannels, string? recordingStagingPath,
        NativeCore.PreviewRecording? preview, PreviewEncoderProgress? encoderProgress,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        Task<long>? videoTask = null;
        Task? audioTask = null;
        var recordingShort = false;
        long drainedFrames = 0;
        var outputClock = new Stopwatch();
        using var pumpCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var recordingWrites = request.Kind == MediaOutputKind.Recording
            ? new CancellationTokenSource() : null;
        try
        {
            // The probe packet only described the input format. The encoder
            // handshake can take hundreds of milliseconds. Align PCM with
            // the first video frame instead of replaying that startup queue.
            if (audioPipe is not null)
                firstAudio = ReadNewestAvailableAudioPacket(
                    cursor => _audioProvider(sessionHandle, cursor), firstAudio?.Sequence ?? 0) ?? firstAudio;
            outputClock.Start();
            var epoch = preview is not null ? Stopwatch.GetTimestamp() - outputClock.ElapsedTicks : 0L;
            if (preview is not null && !preview.Arm(epoch))
                throw new InvalidOperationException(LocalizationService.Get("PreviewRecordingUnavailable"));
            videoTask = request.InterpolateStream
                ? PumpStreamVideoAsync(process, sessionHandle, request, outputClock, pumpCancellation.Token)
                : preview is null
                    ? PumpVideoAsync(process, sessionHandle, request, outputClock,
                        pumpCancellation.Token, recordingWrites?.Token ?? pumpCancellation.Token)
                    : Task.Run(() => PumpPreviewRecordingAsync(process, request, preview, epoch,
                        pumpCancellation.Token, recordingWrites!.Token), CancellationToken.None);
            audioTask = audioPipe is not null
                ? PumpAudioAsync(process, audioPipe, sessionHandle,
                    firstAudio, audioSampleRate, audioChannels,
                    outputClock, pumpCancellation.Token)
                : Task.Delay(Timeout.InfiniteTimeSpan, pumpCancellation.Token);
            var completed = await Task.WhenAny(videoTask, audioTask);
            await completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            if (failure is not null) recordingWrites?.Cancel();
            pumpCancellation.Cancel();
            try { audioPipe?.Dispose(); }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("media-audio-pipe-dispose", "media_output",
                    "audio_pipe_dispose_failed", error);
            }
            // PCM EOF releases the mixer. Finish the in-flight raw frame and
            // any video still due at Stop before closing FFmpeg's stdin.
            if (recordingWrites is not null && videoTask is not null && failure is null)
            {
                recordingWrites.CancelAfter(TimeSpan.FromSeconds(MaximumVideoCatchUpSeconds));
                try
                {
                    drainedFrames = await videoTask.WaitAsync(recordingWrites.Token);
                    if (preview is null)
                        recordingShort = IsRecordingShort(outputClock.Elapsed, request.FrameRate, drainedFrames);
                }
                catch (OperationCanceledException)
                {
                    if (preview is null) recordingShort = true;
                    else failure = new TimeoutException(LocalizationService.Get("PreviewRecordingFailed"));
                }
                catch (Exception error) { failure = error; }
            }
            try { process.StandardInput.Close(); }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("media-stdin-close", "media_output",
                    "stdin_close_failed", error);
            }
            try
            {
                await Task.WhenAll(videoTask ?? Task.CompletedTask,
                    audioTask ?? Task.CompletedTask);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { failure ??= error; }
            var shutdownTimeout = request.Kind == MediaOutputKind.Recording
                ? RecordingFinalizationTimeout : StreamShutdownTimeout;
            try
            {
                using var timeout = new CancellationTokenSource(shutdownTimeout);
                await process.WaitForExitAsync(timeout.Token);
                // Flush asynchronous stderr callbacks before deciding which
                // failure to show. The pipe can break before the final network
                // error has reached ErrorDataReceived.
                process.WaitForExit();
            }
            catch (OperationCanceledException)
            {
                failure ??= new TimeoutException(request.Kind == MediaOutputKind.Recording
                    ? LocalizationService.Get("RecordingFinalizeTimeout")
                    : LocalizationService.Get("StreamingStopTimeout"));
                await KillProcessAsync(process);
            }
            catch (Exception error)
            {
                failure ??= error;
                await KillProcessAsync(process);
            }
            if (TryGetExitCode(process, out var exitCode) && exitCode != 0)
            {
                // The pipe error is a consequence of FFmpeg exiting. Preserve
                // the upstream authentication/network failure collected first.
                if (failure is null || _lastErrorPriority > 1)
                    failure = new InvalidOperationException(
                    string.IsNullOrWhiteSpace(_lastError)
                        ? $"FFmpeg exited with code {exitCode} while finalizing output."
                        : _lastError);
            }
            if (preview is not null)
            {
                var encoded = encoderProgress?.FinalFrames ?? -1;
                DiagnosticLogger.Info("media_output", "preview_recording_encoder",
                    ("written", drainedFrames), ("encoded", encoded), ("success", failure is null && encoded == drainedFrames && drainedFrames > 0));
                if (failure is null && (encoded != drainedFrames || drainedFrames <= 0))
                    failure = new InvalidDataException(LocalizationService.Get("PreviewRecordingFailed"));
                preview.Dispose();
            }
            if (recordingStagingPath is not null)
            {
                var finalized = failure is null;
                if (failure is null)
                {
                    try
                    {
                        PendingRecordingStore.PublishFinalized(recordingStagingPath,
                            request.Destination);
                        // Keep a playable partial recording available to the user.
                        if (recordingShort)
                            failure = new InvalidDataException(LocalizationService.Get("RecordingShort"));
                    }
                    catch (Exception error)
                    {
                        failure = new IOException(
                            $"The finalized recording is retained at {recordingStagingPath} and could not be published for saving.",
                            error);
                    }
                }
                if (!finalized)
                {
                    if (request.FollowPreview && File.Exists(recordingStagingPath) &&
                        new FileInfo(recordingStagingPath).Length > 0)
                        failure = new IOException(LocalizationService.Format("PreviewRecordingPartial",
                            recordingStagingPath, failure?.Message ?? string.Empty), failure);
                    else TryDeleteFile(recordingStagingPath);
                }
            }
            process.Dispose();
            await _lifecycleGate.WaitAsync();
            try
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _runTask = null;
                    _runCancellation?.Dispose();
                    _runCancellation = null;
                    SessionHandle = 0;
                }
            }
            finally { _lifecycleGate.Release(); }
            if (failure is not null)
                DiagnosticLogger.Exception("media_output", "session_failed", failure,
                    ("kind", request.Kind), ("handle", AppLog.Handle(sessionHandle)));
            StatusChanged?.Invoke(failure?.Message ?? "Stopped", failure is not null);
        }
    }

    private sealed class PreviewEncoderProgress
    {
        private long _frames = -1, _finalFrames = -1;
        internal long FinalFrames => Interlocked.Read(ref _finalFrames);

        internal bool Observe(string line)
        {
            var i = line.IndexOf('=');
            if (i < 1) return false;
            var key = line[..i].Trim();
            var value = line[(i+1)..].Trim();
            if (key == "frame")
            {
                if (long.TryParse(value, out var frames)) Interlocked.Exchange(ref _frames, frames);
                return true;
            }
            if (key == "progress")
            {
                if (value == "end") Interlocked.Exchange(ref _finalFrames, Interlocked.Read(ref _frames));
                return true;
            }
            return key is "fps" or "bitrate" or "total_size" or "out_time_us" or "out_time_ms" or "out_time" or
                "dup_frames" or "drop_frames" or "speed" || key.StartsWith("stream_", StringComparison.Ordinal);
        }
    }

    private static async Task<long> PumpPreviewRecordingAsync(Process process, MediaOutputRequest request,
        NativeCore.PreviewRecording preview, long epoch, CancellationToken stop, CancellationToken writes)
    {
        using var cutoff = stop.Register(() => preview.Stop(Stopwatch.GetTimestamp()));
        var writer = new PreviewRecordingMatroska(process.StandardInput.BaseStream, request.Width, request.Height);
        var pixels = new byte[checked((int)(request.Width*request.Height*3/2))];
        var pending = new byte[pixels.Length];
        long pendingTime = -1;
        long TimestampUs(long qpc) => checked((long)((Int128)(qpc - epoch) * 1_000_000 / Stopwatch.Frequency));
        var lastFrame = Stopwatch.StartNew();
        ulong submitted = 0;
        long original = 0, generated = 0;
        try
        {
            await writer.StartAsync(writes);
            while (true)
            {
                writes.ThrowIfCancellationRequested();
                if (process.HasExited) throw new InvalidOperationException(LocalizationService.Get("PreviewRecordingFailed"));
                var status = preview.Read(pixels, out var time, out submitted);
                if (status == 0)
                {
                    if (lastFrame.Elapsed > TimeSpan.FromSeconds(5))
                        throw new TimeoutException(LocalizationService.Get("PreviewRecordingNoFrames"));
                    continue;
                }
                if (status == 3)
                {
                    var count = original + generated;
                    if (submitted != (ulong)count || count == 0)
                        throw new InvalidDataException(LocalizationService.Get("PreviewRecordingFailed"));
                    await writer.WriteAsync(pendingTime, pending, writes, TimestampUs(time));
                    return count;
                }
                if (status is not (1 or 2))
                    throw new InvalidDataException(LocalizationService.Get(status == -2 ?
                        "PreviewRecordingOverloaded" : "PreviewRecordingFailed"));
                // Keep one frame until we know whether it closes the recording.
                if (pendingTime >= 0) await writer.WriteAsync(pendingTime, pending, writes);
                pendingTime = TimestampUs(time);
                (pending, pixels) = (pixels, pending);
                if (status == 1) ++original; else ++generated;
                lastFrame.Restart();
            }
        }
        finally
        {
            DiagnosticLogger.Info("media_output", "preview_recording_frames",
                ("presented", submitted), ("original", original), ("generated", generated));
        }
    }

    private async Task<long> PumpVideoAsync(Process process, ulong sessionHandle,
        MediaOutputRequest request, Stopwatch outputClock, CancellationToken cancellationToken,
        CancellationToken writeToken)
    {
        using var stopClock = cancellationToken.Register(outputClock.Stop);
        var frameInterval = TimeSpan.FromSeconds(1.0 / request.FrameRate);
        var firstFrameWait = Stopwatch.StartNew();
        long framesWritten = 0;
        ReadOnlyMemory<byte> lastFrame = default;
        // Decouple the GPU->CPU frame readback from the pump timer. The
        // readback (materialize_gpu_frame + letterbox + SDR) is synchronous
        // and can exceed the frame interval on weak hardware, which delays
        // the PeriodicTimer tick and produces uneven frame spacing in the
        // recording. A background reader fills a latch at the frame rate;
        // the pump timer takes the latest buffered frame without blocking.
        var latch = new FrameLatch();
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var readerTask = Task.Run(() => FrameReaderAsync(sessionHandle, request.Width,
            request.Height, latch, frameInterval, readerCts.Token), CancellationToken.None);
        try
        {
            using var timer = new PeriodicTimer(frameInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (process.HasExited)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(_lastError)
                        ? LocalizationService.Format("FfmpegExitedFormat", process.ExitCode) : _lastError);
                // The rawvideo input has a fixed frame rate and therefore assigns
                // one frame interval to every frame received. A slow frame copy,
                // resize, encode, or pipe write can make a timer tick miss its
                // deadline; writing only one frame in that case would shorten the
                // resulting recording. Keep the frame count aligned with elapsed
                // wall time and repeat the newest frame to cover missed slots.
                var dueBeforeRead = CalculateDueVideoFrames(outputClock.Elapsed,
                    request.FrameRate, framesWritten);
                if (dueBeforeRead <= 0) continue;
                var buffered = latch.Get();
                if (!buffered.IsEmpty)
                    lastFrame = buffered;
                else if (lastFrame.IsEmpty)
                {
                    if (firstFrameWait.Elapsed > TimeSpan.FromSeconds(5))
                        throw new TimeoutException(LocalizationService.Get("MediaOutputFrameTimeout"));
                    continue;
                }
                await WriteDueFramesAsync();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested &&
            !writeToken.IsCancellationRequested && !lastFrame.IsEmpty)
        {
            outputClock.Stop();
            await WriteDueFramesAsync();
        }
        finally
        {
            readerCts.Cancel();
            try { await readerTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { /* Reader teardown failure does not affect the recording. */ }
        }
        return framesWritten;

        async Task WriteDueFramesAsync()
        {
            var plan = CalculateVideoWritePlan(outputClock.Elapsed, request.FrameRate, framesWritten);
            framesWritten = plan.FramesWrittenBaseline;
            for (long index = 0; index < plan.FramesToWrite; ++index)
            {
                await process.StandardInput.BaseStream.WriteAsync(lastFrame, writeToken);
                ++framesWritten;
            }
        }
    }

    private async Task<long> PumpStreamVideoAsync(Process process, ulong sessionHandle,
        MediaOutputRequest request, Stopwatch outputClock, CancellationToken cancellationToken)
    {
        using var stopClock = cancellationToken.Register(outputClock.Stop);
        const int rate = MediaOutputRequest.InterpolatedStreamRate;
        var epoch = Stopwatch.GetTimestamp() - outputClock.ElapsedTicks;
        var tick = Stopwatch.Frequency / rate;
        using var preview = _timedFrameProvider is null ? null :
            NativeCore.DlssOutput.Open(sessionHandle, request.Width, request.Height, requireTiming: true);
        var bytes = checked((int)(request.Width * request.Height * 3 / 2));
        var timedOriginals = preview is null ? null : new TimedOriginalQueue(bytes);
        var originals = preview is null ? new FrameLatch() : null;
        byte[]? scratch = preview is null ? null : new byte[bytes];
        byte[]? held = preview is null ? null : new byte[bytes];
        // Match the tap's short GPU readback delay without moving the encoder/PCM clock.
        var delay = preview is null ? TimeSpan.Zero : TimeSpan.FromMilliseconds(32);
        using var readerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sourceInterval = TimeSpan.FromSeconds(1.0 / 60);
        var readerTask = Task.Run(() => timedOriginals is not null
            ? OrderedFrameReaderAsync(sessionHandle, request, timedOriginals, sourceInterval, readerCts.Token)
            : FrameReaderAsync(sessionHandle, request.Width, request.Height, originals!, sourceInterval, readerCts.Token),
            CancellationToken.None);
        var firstFrameWait = Stopwatch.StartNew();
        long framesWritten = 0, generated = 0, previewOriginal = 0, raw = 0, repeated = 0, staleTap = 0;
        var content = new StreamContentOrder();
        ReadOnlyMemory<byte> lastFrame = default;
        try
        {
            using var timer = new CameraFrameTimer(TimeSpan.FromSeconds(1.0 / rate));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (process.HasExited)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(_lastError)
                        ? LocalizationService.Format("FfmpegExitedFormat", process.ExitCode) : _lastError);
                var elapsed = outputClock.Elapsed - delay;
                var plan = CalculateVideoWritePlan(elapsed, rate, framesWritten);
                for (long i = 0; i < plan.FramesToWrite; ++i)
                {
                    var time = epoch + (long)(framesWritten * (double)Stopwatch.Frequency / rate);
                    int selected = 0;
                    if (preview is not null)
                    {
                        var kind = preview.ReadTimed(time, tick, scratch!, out var timestamp);
                        if (kind is 1 or 2 && content.TryAdvance(timestamp))
                            selected = kind;
                        else
                        {
                            if (kind != 0) ++staleTap;
                            if (timedOriginals!.TryCopy(time, content.Current, scratch!, out timestamp) &&
                                content.TryAdvance(timestamp))
                                selected = 3;
                        }
                        // Never expose the previously encoded pixels to a discarded
                        // tap read. The scratch and held buffers exchange ownership.
                        if (selected != 0)
                        {
                            (scratch, held) = (held, scratch);
                            lastFrame = held!;
                        }
                    }
                    else
                    {
                        // Legacy core or no preview subscription: a single raw source cannot
                        // race a delayed tap, so retain the existing raw-only fallback.
                        var original = originals!.Get();
                        if (!original.IsEmpty)
                        {
                            if (!original.Equals(lastFrame)) selected = 3;
                            lastFrame = original;
                        }
                    }
                    if (lastFrame.IsEmpty)
                    {
                        if (firstFrameWait.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException(LocalizationService.Get("MediaOutputFrameTimeout"));
                        break;
                    }
                    await process.StandardInput.BaseStream.WriteAsync(lastFrame, cancellationToken);
                    ++framesWritten;
                    if (selected == 2) ++generated;
                    else if (selected == 1) ++previewOriginal;
                    else if (selected == 3) ++raw;
                    else ++repeated;
                }
            }
        }
        finally
        {
            readerCts.Cancel();
            DiagnosticLogger.Info("media_output", "stream_frames", ("fps", rate),
                ("written", framesWritten), ("dlss_generated", generated), ("dlss_original", previewOriginal),
                ("raw_original", raw), ("repeated", repeated), ("stale_tap", staleTap));
            try { await readerTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { /* Reader teardown should not hide the output's original error. */ }
        }
        return framesWritten;
    }

    private async Task OrderedFrameReaderAsync(ulong sessionHandle, MediaOutputRequest request,
        TimedOriginalQueue originals, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                var sampledAt = Stopwatch.GetTimestamp();
                var frame = _timedFrameProvider!(sessionHandle, request.Width, request.Height);
                if (frame is { ContentTimeNs: > 0 })
                    originals.Publish(GetNv12FramePayload(frame, request.Width, request.Height),
                        sampledAt, frame.ContentTimeNs);
            }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("stream-ordered-original", "media_output",
                    "stream_original_read_failed", error);
            }
        }
    }

    internal sealed class StreamContentOrder
    {
        internal long Current { get; private set; }

        internal bool TryAdvance(long contentNs)
        {
            if (contentNs <= Current) return false;
            Current = contentNs;
            return true;
        }
    }

    // Raw frames are sampled into a short history. The encoder only uses
    // samples available by its (delayed) slot, not the latest wall-clock frame.
    // The separate content floor is shared with frames from the preview tap.
    internal sealed class TimedOriginalQueue(int bytes)
    {
        private sealed record Item(byte[] Pixels, long SampledAt, long ContentNs);
        private readonly object _gate = new();
        private readonly Item?[] _items = new Item?[Math.Clamp(64 * 1024 * 1024 / bytes, 2, 6)];
        private int _next, _count;
        private long _lastContent;

        internal void Publish(ReadOnlyMemory<byte> frame, long sampledAt, long contentNs)
        {
            if (frame.Length != bytes || sampledAt <= 0) return;
            lock (_gate)
            {
                if (contentNs <= _lastContent) return;
                var pixels = _items[_next]?.Pixels ?? new byte[bytes];
                frame.Span.CopyTo(pixels);
                _items[_next] = new(pixels, sampledAt, contentNs);
                _next = (_next + 1) % _items.Length;
                _count = Math.Min(_count + 1, _items.Length);
                _lastContent = contentNs;
            }
        }

        internal bool TryCopy(long slot, long afterContent, byte[] pixels, out long contentNs)
        {
            lock (_gate)
            {
                for (var age = 1; age <= _count; ++age)
                {
                    var item = _items[(_next + _items.Length - age) % _items.Length]!;
                    if (item.ContentNs <= afterContent) break;
                    // Slot zero predates the reader. Bootstrap with the oldest
                    // available sample, then enforce the slot boundary strictly.
                    if (item.SampledAt > slot && (afterContent != 0 || age != _count)) continue;
                    item.Pixels.CopyTo(pixels, 0);
                    contentNs = item.ContentNs;
                    return true;
                }
            }
            contentNs = 0;
            return false;
        }
    }

    private async Task FrameReaderAsync(ulong sessionHandle, uint width,
        uint height, FrameLatch latch, TimeSpan interval,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                var frame = _frameProvider(sessionHandle, width, height);
                if (frame is not null)
                    latch.Publish(GetNv12FramePayload(frame, width, height));
            }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("media-output-frame-read", "media_output",
                    "frame_read_failed", error);
            }
        }
    }

    internal static (int Priority, string Message) DescribeOutputError(string line)
    {
        if (line.Contains("401", StringComparison.Ordinal) &&
            (line.Contains("HTTP", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)))
            return (4, LocalizationService.Get("StreamingUnauthorized"));
        if (line.Contains("403", StringComparison.Ordinal) &&
            (line.Contains("HTTP", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)))
            return (4, LocalizationService.Get("StreamingForbidden"));
        if (line.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Error number -107 occurred", StringComparison.OrdinalIgnoreCase))
            return (3, LocalizationService.Get("StreamingConnectionRefused"));
        if (line.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Connection timeout", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Error number -138 occurred", StringComparison.OrdinalIgnoreCase))
            return (3, LocalizationService.Get("StreamingConnectionTimeout"));
        if (line.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("No route to host", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Failed to resolve", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Error number -110 occurred", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Error number -118 occurred", StringComparison.OrdinalIgnoreCase))
            return (3, LocalizationService.Get("StreamingHostUnreachable"));
        return (1, line);
    }

    internal static bool IsRecordingShort(TimeSpan elapsed, int frameRate, long framesWritten) =>
        framesWritten == 0 || CalculateDueVideoFrames(elapsed, frameRate, framesWritten) >
            Math.Max(2, frameRate / 5);

    internal static long CalculateDueVideoFrames(TimeSpan elapsed,
        int frameRate, long framesWritten)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfNegative(framesWritten);
        if (elapsed <= TimeSpan.Zero) return 0;
        var due = (long)Math.Round(elapsed.TotalSeconds * frameRate,
            MidpointRounding.AwayFromZero);
        return Math.Max(0, due - framesWritten);
    }

    internal static (long FramesToWrite, long FramesWrittenBaseline)
        CalculateVideoWritePlan(TimeSpan elapsed, int frameRate,
            long framesWritten)
    {
        var framesToWrite = CalculateDueVideoFrames(elapsed, frameRate,
            framesWritten);
        var maximumCatchUpFrames = checked((long)frameRate *
            MaximumVideoCatchUpSeconds);
        if (framesToWrite <= maximumCatchUpFrames)
            return (framesToWrite, framesWritten);

        // Raw video timestamps count bytes actually written. Advancing only
        // this counter drops time from video while PCM keeps its full duration,
        // permanently delaying the sound after a stall. Bound each write burst,
        // retain the debt and reuse the latest frame without allocating a queue.
        return (maximumCatchUpFrames, framesWritten);
    }

    private async Task PumpAudioAsync(Process process, Stream output,
        ulong sessionHandle, AudioPacket? firstAudio, uint outputSampleRate,
        ushort outputChannels, Stopwatch audioClock, CancellationToken cancellationToken)
    {
        var blockAlign = checked(outputChannels * sizeof(short));
        var bytesPerSecond = checked((long)outputSampleRate * blockAlign);
        var normalizer = new Pcm16AudioNormalizer(outputSampleRate, outputChannels);
        var sequence = firstAudio?.Sequence ?? 0;
        long emittedBytes = 0;
        if (firstAudio is not null)
        {
            var pcm = normalizer.Convert(firstAudio);
            if (pcm.Length != 0)
            {
                await output.WriteAsync(pcm, cancellationToken);
                emittedBytes = pcm.Length;
            }
        }
        var lastRealPacket = Stopwatch.StartNew();
        var silenceChunkBytes = checked((int)Math.Max(blockAlign,
            bytesPerSecond / 50 / blockAlign * blockAlign));
        var silence = new byte[silenceChunkBytes];
        var insertedSilence = firstAudio is null;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (process.HasExited)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(_lastError)
                    ? LocalizationService.Format("FfmpegExitedFormat", process.ExitCode) : _lastError);
            var packet = insertedSilence
                ? ReadNewestAvailableAudioPacket(
                    cursor => _audioProvider(sessionHandle, cursor), sequence)
                : _audioProvider(sessionHandle, sequence);
            if (packet is null)
            {
                if (firstAudio is null || lastRealPacket.Elapsed >= AudioSilenceGrace)
                {
                    var targetBytes = checked(
                        (long)(audioClock.Elapsed.TotalSeconds * bytesPerSecond));
                    var missingBytes = targetBytes - emittedBytes;
                    var bytesToWrite = checked((int)Math.Min(
                        Math.Max(0, missingBytes), silence.Length));
                    bytesToWrite -= bytesToWrite % blockAlign;
                    if (bytesToWrite > 0)
                    {
                        await output.WriteAsync(
                            silence.AsMemory(0, bytesToWrite), cancellationToken);
                        emittedBytes = checked(emittedBytes + bytesToWrite);
                        insertedSilence = true;
                        continue;
                    }
                }
                await Task.Delay(5, cancellationToken);
                continue;
            }
            if (packet.Sequence <= sequence)
                throw new InvalidDataException(
                    LocalizationService.Get("MediaOutputAudioStalled"));
            var normalized = normalizer.Convert(packet);
            if (normalized.Length != 0)
            {
                await output.WriteAsync(normalized, cancellationToken);
                emittedBytes = checked(emittedBytes + normalized.Length);
            }
            sequence = packet.Sequence;
            lastRealPacket.Restart();
            insertedSilence = false;
        }
    }

    internal sealed class Pcm16AudioNormalizer
    {
        private readonly uint _targetSampleRate;
        private readonly ushort _targetChannels;
        private uint _sourceSampleRate;
        private ushort _sourceChannels;
        private long _rateRemainder;

        internal Pcm16AudioNormalizer(uint targetSampleRate, ushort targetChannels)
        {
            if (targetSampleRate is < 8000 or > 192000)
                throw new ArgumentOutOfRangeException(nameof(targetSampleRate));
            if (targetChannels is < 1 or > 8)
                throw new ArgumentOutOfRangeException(nameof(targetChannels));
            _targetSampleRate = targetSampleRate;
            _targetChannels = targetChannels;
        }

        internal byte[] Convert(AudioPacket packet)
        {
            if (packet.SampleRate is < 8000 or > 192000 ||
                packet.Channels is < 1 or > 8 || packet.BitsPerSample != 16)
                throw new InvalidDataException(
                    LocalizationService.Get("MediaOutputAudioUnsupported"));
            var sourceBlockAlign = checked(packet.Channels * sizeof(short));
            if (packet.Pcm.Length == 0 || packet.Pcm.Length % sourceBlockAlign != 0)
                throw new InvalidDataException(
                    LocalizationService.Get("MediaOutputAudioInvalid"));
            if (packet.SampleRate == _targetSampleRate &&
                packet.Channels == _targetChannels)
                return packet.Pcm;

            if (_sourceSampleRate != packet.SampleRate ||
                _sourceChannels != packet.Channels)
            {
                _sourceSampleRate = packet.SampleRate;
                _sourceChannels = packet.Channels;
                _rateRemainder = 0;
            }

            var sourceFrames = packet.Pcm.Length / sourceBlockAlign;
            var scaledFrames = checked((long)sourceFrames * _targetSampleRate +
                _rateRemainder);
            var targetFrames = checked((int)(scaledFrames / packet.SampleRate));
            _rateRemainder = scaledFrames % packet.SampleRate;
            if (targetFrames == 0) return [];

            var targetBlockAlign = checked(_targetChannels * sizeof(short));
            var output = new byte[checked(targetFrames * targetBlockAlign)];
            var source = packet.Pcm.AsSpan();
            for (var targetFrame = 0; targetFrame < targetFrames; ++targetFrame)
            {
                var position = targetFrames == 1 || sourceFrames == 1
                    ? 0
                    : (double)targetFrame * (sourceFrames - 1) / (targetFrames - 1);
                var lowerFrame = (int)position;
                var upperFrame = Math.Min(lowerFrame + 1, sourceFrames - 1);
                var fraction = position - lowerFrame;
                for (var targetChannel = 0;
                     targetChannel < _targetChannels; ++targetChannel)
                {
                    var sample = ReadMappedSample(source, lowerFrame, upperFrame,
                        fraction, packet.Channels, targetChannel, _targetChannels);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(
                        (targetFrame * _targetChannels + targetChannel) * sizeof(short),
                        sizeof(short)), sample);
                }
            }
            return output;
        }

        private static short ReadMappedSample(ReadOnlySpan<byte> source,
            int lowerFrame, int upperFrame, double fraction,
            ushort sourceChannels, int targetChannel, ushort targetChannels)
        {
            if (targetChannels == 1 && sourceChannels > 1)
            {
                double mixed = 0;
                for (var channel = 0; channel < sourceChannels; ++channel)
                    mixed += Interpolate(source, lowerFrame, upperFrame,
                        fraction, sourceChannels, channel);
                return ClampSample(mixed / sourceChannels);
            }
            var sourceChannel = sourceChannels == 1 ? 0 :
                Math.Min(targetChannel, sourceChannels - 1);
            return ClampSample(Interpolate(source, lowerFrame, upperFrame,
                fraction, sourceChannels, sourceChannel));
        }

        private static double Interpolate(ReadOnlySpan<byte> source,
            int lowerFrame, int upperFrame, double fraction,
            ushort channels, int channel)
        {
            var lower = ReadSample(source, lowerFrame, channels, channel);
            var upper = ReadSample(source, upperFrame, channels, channel);
            return lower + (upper - lower) * fraction;
        }

        private static short ReadSample(ReadOnlySpan<byte> source, int frame,
            ushort channels, int channel) => BinaryPrimitives.ReadInt16LittleEndian(
                source.Slice((frame * channels + channel) * sizeof(short),
                    sizeof(short)));

        private static short ClampSample(double value) => checked((short)Math.Clamp(
            Math.Round(value, MidpointRounding.AwayFromZero), short.MinValue,
            short.MaxValue));
    }

    private async Task<AudioPacket?> TryWaitForAudioAsync(ulong sessionHandle,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromMilliseconds(250))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packet = ReadNewestAvailableAudioPacket(
                cursor => _audioProvider(sessionHandle, cursor), 0);
            if (packet is { SampleRate: >= 8000 and <= 192000,
                    Channels: >= 1 and <= 8, BitsPerSample: 16 } &&
                packet.Pcm.Length != 0 &&
                packet.Pcm.Length % (packet.Channels * sizeof(short)) == 0)
                return packet;
            await Task.Delay(20, cancellationToken);
        }
        return null;
    }

    internal static AudioPacket? ReadNewestAvailableAudioPacket(
        Func<ulong, AudioPacket?> provider, ulong afterSequence)
    {
        AudioPacket? newest = null;
        var cursor = afterSequence;
        for (var index = 0; index < MaximumAudioDrainPackets; ++index)
        {
            var packet = provider(cursor);
            if (packet is null) break;
            if (packet.Sequence <= cursor)
                throw new InvalidDataException(
                    LocalizationService.Get("MediaOutputAudioStalled"));
            newest = packet;
            cursor = packet.Sequence;
        }
        return newest;
    }

    internal static ReadOnlyMemory<byte> GetNv12FramePayload(Nv12VideoFrame frame,
        uint width, uint height)
    {
        var targetBytes = checked((int)((ulong)width * height * 3U / 2U));
        if (width == 0 || height == 0 || (width & 1U) != 0 ||
            (height & 1U) != 0 || frame.Width != width ||
            frame.Height != height || frame.Stride != width ||
            frame.Pixels.Length < targetBytes)
            throw new InvalidDataException(LocalizationService.Get("MediaOutputFrameInvalid"));
        return frame.Pixels.AsMemory(0, targetBytes);
    }

    private static Process CreateProcess(string path, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return new Process { StartInfo = start, EnableRaisingEvents = true };
    }

    internal static IReadOnlyList<string> BuildArguments(MediaOutputRequest request,
        MediaOutputCapabilities capabilities,
        string? audioPipePath = @"\\.\pipe\iphoneMirror-audio-test",
        uint audioSampleRate = 48000, ushort audioChannels = 2,
        bool includeAudio = true)
    {
        if (request.DeviceAudioOffsetMs is < -MediaOutputRequest.MaxAudioOffsetMs or > MediaOutputRequest.MaxAudioOffsetMs)
            throw new ArgumentOutOfRangeException(nameof(request.DeviceAudioOffsetMs));
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-nostdin",
        };
        if (!includeAudio && !string.IsNullOrWhiteSpace(request.MicrophoneDevice))
            throw new InvalidOperationException(LocalizationService.Get("MicrophoneAudioRequired"));
        if (includeAudio)
        {
            if (string.IsNullOrWhiteSpace(audioPipePath))
                throw new ArgumentException("An audio pipe is required when audio is enabled.",
                    nameof(audioPipePath));
            args.AddRange([
                "-thread_queue_size", "512", "-f", "s16le",
                "-ar", audioSampleRate.ToString(), "-ac", audioChannels.ToString(),
                "-i", audioPipePath,
            ]);
        }
        if (request.FollowPreview)
            args.AddRange(["-copyts", "-nostats", "-progress", "pipe:2", "-f", "matroska",
                "-color_range", "pc", "-colorspace", "bt709", "-color_primaries", "bt709",
                "-color_trc", "bt709", "-i", "pipe:0"]);
        else
            args.AddRange([
                "-f", "rawvideo", "-pixel_format", "nv12",
                "-video_size", $"{request.Width}x{request.Height}",
                "-framerate", request.OutputRate.ToString(),
                "-color_range", "pc", "-colorspace", "bt709",
                "-color_primaries", "bt709", "-color_trc", "bt709",
                "-i", "pipe:0",
            ]);
        if (includeAudio)
        {
            // Shift only the device track, before any microphone mix. Reset
            // trimmed timestamps so advancing a late track also works in MP4.
            var offset = request.DeviceAudioOffsetMs;
            var filter = offset switch
            {
                > 0 => FormattableString.Invariant($"adelay={offset}:all=1"),
                < 0 => FormattableString.Invariant($"atrim=start_sample={(-(long)offset * audioSampleRate + 500) / 1000},asetpts=PTS-STARTPTS"),
                _ => "",
            };
            // FFmpeg opens inputs sequentially. Opening the named audio pipe
            // first lets StartAsync complete its handshake before video data
            // is pumped into stdin.
            if (!string.IsNullOrWhiteSpace(request.MicrophoneDevice))
            {
                // The first amix input ends with our audio pipe. Adding -shortest
                // also couples the video encoder's lookahead to the mixer. With
                // AMF this can stall PCM reads and truncate an otherwise valid MP4.
                args.AddRange([
                    "-thread_queue_size", "128", "-f", "dshow",
                    "-audio_buffer_size", "50", "-i", "audio=" + request.MicrophoneDevice,
                    "-filter_complex", MediaOutputMicrophone.BuildMixFilter(filter),
                    "-map", "1:v:0", "-map", "[mixed]",
                ]);
            }
            else
            {
                args.AddRange(["-map", "1:v:0", "-map", "0:a:0"]);
                if (filter.Length > 0) args.AddRange(["-af", filter]);
            }
        }
        else
        {
            args.AddRange(["-map", "0:v:0", "-an"]);
        }
        args.AddRange(["-c:v", capabilities.PreferredH264Encoder]);
        AddEncoderOptions(args, capabilities.PreferredH264Encoder, request.Kind);
        if (request.FollowPreview)
            args.AddRange(["-fps_mode", "passthrough", "-enc_time_base", "1:1000000",
                "-video_track_timescale", "1000000", "-movie_timescale", "1000000", "-bf", "0"]);
        args.AddRange([
            "-color_range", "pc", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-color_trc", "bt709",
            "-pix_fmt", EncoderPixelFormat(capabilities.PreferredH264Encoder),
            "-g", (request.OutputRate * 2).ToString(),
            "-b:v", $"{request.BitrateKbps}k", "-maxrate", $"{request.BitrateKbps}k",
            "-bufsize", $"{request.BitrateKbps * 2}k",
        ]);
        if (includeAudio)
            args.AddRange(request.Kind == MediaOutputKind.Whip
                ? ["-c:a", "libopus", "-ac", "2", "-b:a", "128k"]
                : ["-c:a", "aac", "-b:a", "192k"]);
        switch (request.Kind)
        {
            case MediaOutputKind.Recording:
                args.AddRange(["-movflags", "+faststart", "-y", request.Destination]);
                break;
            case MediaOutputKind.Rtmp:
                args.AddRange(["-f", "flv", request.Destination]);
                break;
            case MediaOutputKind.Srt:
                args.AddRange(["-f", "mpegts", request.Destination]);
                break;
            case MediaOutputKind.Whip:
                var token = NormalizeWhipToken(request.Authorization);
                if (!string.IsNullOrEmpty(token))
                    args.AddRange(["-authorization", token]);
                args.AddRange(["-f", "whip", request.Destination]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(request),
                    "Unsupported media output kind.");
        }
        return args;
    }

    internal static string SelectPreferredH264Encoder(string encoders)
    {
        return FindH264EncoderCandidates(encoders).FirstOrDefault() ?? string.Empty;
    }

    internal static IReadOnlyList<string> FindH264EncoderCandidates(string encoders)
    {
        string[] preference =
        [
            "h264_nvenc",
            "h264_amf",
            "h264_qsv",
            "h264_mf",
            "libx264",
        ];
        return preference.Where(candidate => HasToken(encoders, candidate)).ToArray();
    }

    internal static MediaOutputCapabilities CreateCapabilities(string path,
        string encoders, string protocols, string muxers)
    {
        var preferredEncoder = SelectPreferredH264Encoder(encoders);
        var encoderCandidates = FindH264EncoderCandidates(encoders);
        var h264 = !string.IsNullOrWhiteSpace(preferredEncoder);
        var aac = HasToken(encoders, "aac");
        var opus = HasToken(encoders, "libopus");
        var rtmp = HasToken(protocols, "rtmp") && HasToken(muxers, "flv");
        var srt = HasToken(protocols, "srt") && HasToken(muxers, "mpegts");
        var whip = HasToken(muxers, "whip");
        return new(true, h264, aac, opus, rtmp, srt, whip, preferredEncoder, path,
            $"{Path.GetFileName(path)} / {preferredEncoder}")
        {
            H264EncoderCandidates = encoderCandidates,
        };
    }

    private static async Task<MediaOutputCapabilities> ResolveWorkingEncoderAsync(
        MediaOutputCapabilities capabilities, uint width, uint height,
        CancellationToken cancellationToken)
    {
        var candidates = capabilities.H264EncoderCandidates.Count == 0
            ? [capabilities.PreferredH264Encoder]
            : capabilities.H264EncoderCandidates;
        var ordered = candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .OrderByDescending(candidate => string.Equals(candidate,
                capabilities.PreferredH264Encoder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var encoder in ordered)
        {
            var usable = await CanEncodeNv12FrameAsync(capabilities.FfmpegPath,
                encoder, width, height, cancellationToken);
            DiagnosticLogger.Info("media_output", "encoder_probe",
                ("file", Path.GetFileName(capabilities.FfmpegPath)),
                ("encoder", encoder), ("width", width), ("height", height),
                ("usable", usable));
            if (usable)
            {
                return capabilities with
                {
                    HasH264Encoder = true,
                    PreferredH264Encoder = encoder,
                    Detail = $"{Path.GetFileName(capabilities.FfmpegPath)} / {encoder}",
                };
            }
        }
        return capabilities with
        {
            HasH264Encoder = false,
            PreferredH264Encoder = string.Empty,
            Detail = LocalizationService.Format("FfmpegNoUsableEncoderFormat", Path.GetFileName(capabilities.FfmpegPath)),
        };
    }

    private static async Task<bool> CanEncodeNv12FrameAsync(string path,
        string encoder, uint width, uint height, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(encoder) ||
            width == 0 || height == 0 || (width & 1U) != 0 || (height & 1U) != 0)
            return false;
        var start = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "rawvideo", "-pixel_format", "nv12",
            "-video_size", $"{width}x{height}", "-framerate", "30",
            "-color_range", "pc", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-color_trc", "bt709",
            "-i", "pipe:0", "-frames:v", "1", "-an", "-c:v", encoder,
        };
        AddEncoderOptions(arguments, encoder, MediaOutputKind.Recording);
        arguments.AddRange([
            "-color_range", "pc", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-color_trc", "bt709",
            "-pix_fmt", EncoderPixelFormat(encoder), "-f", "null", "-",
        ]);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        var started = false;
        try
        {
            if (!process.Start()) return false;
            started = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var errorOutput = process.StandardError.ReadToEndAsync(timeout.Token);
            var yBytes64 = CalculateLumaPlaneSize(width, height);
            if (yBytes64 > int.MaxValue * 2L / 3L) return false;
            var yBytes = checked((int)yBytes64);
            var frame = new byte[checked(yBytes + yBytes / 2)];
            Array.Fill(frame, (byte)16, 0, yBytes);
            Array.Fill(frame, (byte)128, yBytes, frame.Length - yBytes);
            await process.StandardInput.BaseStream.WriteAsync(frame, timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            _ = await errorOutput;
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or
                                              System.ComponentModel.Win32Exception) { }
            }
        }

        static long CalculateLumaPlaneSize(uint frameWidth, uint frameHeight) =>
            checked((long)frameWidth * frameHeight);
    }

    private static void AddEncoderOptions(List<string> arguments, string encoder,
        MediaOutputKind kind)
    {
        if (string.Equals(encoder, "libx264", StringComparison.OrdinalIgnoreCase))
            arguments.AddRange(["-preset", "veryfast", "-tune", "zerolatency"]);
        else if (string.Equals(encoder, "h264_nvenc", StringComparison.OrdinalIgnoreCase))
            arguments.AddRange(["-preset", "p4", "-tune",
                kind == MediaOutputKind.Recording ? "hq" : "ll"]);
        else if (string.Equals(encoder, "h264_amf", StringComparison.OrdinalIgnoreCase))
            // Both outputs are live inputs. AMF's offline quality preset can
            // accept a single-frame probe yet fall far behind real-time capture.
            arguments.AddRange(["-usage", "lowlatency"]);
        else if (string.Equals(encoder, "h264_qsv", StringComparison.OrdinalIgnoreCase))
            arguments.AddRange(["-preset", kind == MediaOutputKind.Recording
                ? "medium" : "veryfast"]);
        else if (string.Equals(encoder, "h264_mf", StringComparison.OrdinalIgnoreCase))
            arguments.AddRange(["-hw_encoding", "1", "-scenario",
                kind == MediaOutputKind.Recording ? "archive" : "live_streaming"]);
    }

    private static string EncoderPixelFormat(string encoder) =>
        string.Equals(encoder, "libx264", StringComparison.OrdinalIgnoreCase)
            ? "yuv420p" : "nv12";

    private static void Validate(MediaOutputRequest request, MediaOutputCapabilities capabilities)
    {
        if (request.FollowPreview && request.Kind != MediaOutputKind.Recording)
            throw new ArgumentException(nameof(request.FollowPreview));
        if (request.InterpolateStream && request.Kind == MediaOutputKind.Recording)
            throw new ArgumentException(nameof(request.InterpolateStream));
        if (!capabilities.FfmpegAvailable || !capabilities.HasH264Encoder)
            throw new InvalidOperationException(LocalizationService.Get("FfmpegEncoderUnavailable"));
        if (!capabilities.Supports(request.Kind))
            throw new InvalidOperationException(LocalizationService.Get("FfmpegProtocolUnavailable"));
        if (request.Width is < 160 or > 3840 || request.Height is < 160 or > 2160 ||
            (request.Width & 1) != 0 || (request.Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(request), LocalizationService.Get("MediaOutputInvalidDimensions"));
        if ((!request.InterpolateStream && request.FrameRate is < 10 or > 60) ||
            request.BitrateKbps is < 500 or > 50000)
            throw new ArgumentOutOfRangeException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Destination))
            throw new ArgumentException(LocalizationService.Get("MediaOutputDestinationRequired"), nameof(request));
        if (request.Kind == MediaOutputKind.Rtmp && (!capabilities.HasRtmp ||
            !HasScheme(request.Destination, "rtmp", "rtmps")))
            throw new ArgumentException(LocalizationService.Get("MediaOutputRtmpAddressRequired"));
        if (request.Kind == MediaOutputKind.Srt && (!capabilities.HasSrt ||
            !HasScheme(request.Destination, "srt")))
            throw new ArgumentException(LocalizationService.Get("MediaOutputSrtAddressRequired"));
        if (request.Kind == MediaOutputKind.Whip && (!capabilities.HasWhip ||
            !HasScheme(request.Destination, "http", "https")))
            throw new ArgumentException(LocalizationService.Get("MediaOutputWhipAddressRequired"));
    }

    private static bool HasScheme(string value, params string[] schemes) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        schemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeWhipToken(string value)
    {
        var token = value.Trim();
        const string prefix = "Bearer";
        if (token.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (token.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
            token = token[(prefix.Length + 1)..].Trim();
        return token;
    }

    private static bool HasToken(string text, string token) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Contains(token, StringComparer.OrdinalIgnoreCase);

    private async Task ObserveStartupAsync(Process process,
        CancellationToken cancellationToken)
    {
        using var startupCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupCancellation.CancelAfter(StartupObservationWindow);
        try
        {
            await process.WaitForExitAsync(startupCancellation.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited) return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await ThrowStartupExitAsync(process, cancellationToken);
    }

    private async Task ThrowStartupExitAsync(Process process,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        process.WaitForExit();
        await Task.Yield();
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(_lastError)
            ? LocalizationService.Format("FfmpegStartupExitedFormat", process.ExitCode)
            : _lastError);
    }

    private static async Task DisposeFailedStartAsync(Process process)
    {
        try
        {
            try { process.StandardInput.Close(); }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("media-failed-stdin-close", "media_output",
                    "failed_start_stdin_close_failed", error);
            }
            await KillProcessAsync(process);
        }
        finally { process.Dispose(); }
    }

    private static async Task KillProcessAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            using var timeout =
                new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception error)
        {
            // Cleanup must not replace the original media-output failure.
            DiagnosticLogger.Exception("media_output", "process_kill_failed", error);
        }
    }

    private static bool TryGetExitCode(Process process, out int exitCode)
    {
        try
        {
            if (process.HasExited)
            {
                exitCode = process.ExitCode;
                return true;
            }
        }
        catch (Exception error)
        {
            // The caller already retains any shutdown or pump failure.
            DiagnosticLogger.ExceptionOnce("media-exit-code", "media_output",
                "exit_code_read_failed", error);
        }
        exitCode = 0;
        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or
                                      UnauthorizedAccessException)
        {
            DiagnosticLogger.Exception("media_output", "temporary_file_delete_failed",
                error, ("file", Path.GetFileName(path)));
        }
    }

    internal static IReadOnlyList<string> ParseFfmpegLocations(string output)
    {
        var paths = new List<string>();
        foreach (var line in output.Split(['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!File.Exists(line) || paths.Contains(line,
                    StringComparer.OrdinalIgnoreCase)) continue;
            paths.Add(line);
        }
        return paths;
    }

    private static async Task<IReadOnlyList<string>> FindFfmpegCandidatesAsync(
        CancellationToken cancellationToken)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe"),
        };
        candidates = candidates.Where(path => File.Exists(path) &&
            RuntimeBinaryIntegrity.IsTrustedFfmpeg(path)).ToList();
        Process? process = null;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "where.exe",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.ArgumentList.Add("ffmpeg.exe");
            process = Process.Start(start);
            if (process is null) return candidates;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask + await errorTask;
            foreach (var path in ParseFfmpegLocations(output))
            {
                if (RuntimeBinaryIntegrity.IsTrustedFfmpeg(path) &&
                    !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(path);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            DiagnosticLogger.Info("media_output", "ffmpeg_discovery_timeout");
        }
        catch (Exception error)
        {
            TryKillProcess(process);
            DiagnosticLogger.ExceptionOnce("ffmpeg-discovery", "media_output",
                "ffmpeg_discovery_failed", error);
        }
        finally
        {
            process?.Dispose();
        }
        return candidates;
    }

    private static void TryKillProcess(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or
                                      System.ComponentModel.Win32Exception or
                                      NotSupportedException)
        {
            DiagnosticLogger.ExceptionOnce("ffmpeg-discovery-kill", "media_output",
                "ffmpeg_discovery_kill_failed", error);
        }
    }

    private static async Task<string> RunProbeAsync(string path,
        IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = path, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ??
            throw new InvalidOperationException(LocalizationService.Get("FfmpegStartFailed"));
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdout + await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException(output.Trim());
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleGate.Dispose();
    }

    internal sealed class FrameLatch
    {
        private readonly object _gate = new();
        private byte[]? _producerBuffer;
        private byte[]? _pendingBuffer;
        private byte[]? _consumerBuffer;
        private int _pendingLength;
        private int _consumerLength;
        private bool _hasPending;

        // One producer and one consumer. Three owned buffers let readback
        // replace pending frames while the consumer awaits a slow pipe write.
        internal void Publish(ReadOnlyMemory<byte> frame)
        {
            if (frame.IsEmpty) return;
            if (_producerBuffer is null || _producerBuffer.Length < frame.Length)
                _producerBuffer = new byte[frame.Length];
            frame.Span.CopyTo(_producerBuffer);
            lock (_gate)
            {
                (_producerBuffer, _pendingBuffer) = (_pendingBuffer, _producerBuffer);
                _pendingLength = frame.Length;
                _hasPending = true;
            }
        }

        // Returned bytes remain stable until this consumer calls Get again.
        // PumpVideoAsync finishes all writes before acquiring its next frame.
        internal ReadOnlyMemory<byte> Get()
        {
            lock (_gate)
            {
                if (_hasPending)
                {
                    (_consumerBuffer, _pendingBuffer) = (_pendingBuffer, _consumerBuffer);
                    _consumerLength = _pendingLength;
                    _hasPending = false;
                }
                return _consumerBuffer.AsMemory(0, _consumerLength);
            }
        }
    }
}
