using System.Diagnostics;
using System.IO;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static MediaOutputRequest CreateLiveRecordingRequest(string path, uint width, uint height,
        int fps, int bitrate, string? microphone = null) =>
        new(MediaOutputKind.Recording, path, width, height, fps, bitrate, MicrophoneDevice: microphone);

    private static async Task<int> RunLiveRecordingAsync(string[] args)
    {
        string? encoder = null;
        if (args is [.., "--encoder", var requested])
        {
            encoder = requested;
            args = args[..^2];
        }
        if (args.Length is < 6 or > 9 ||
            !uint.TryParse(args[1], out var width) || width == 0 || width % 2 != 0 ||
            !uint.TryParse(args[2], out var height) || height == 0 || height % 2 != 0 ||
            !int.TryParse(args[3], out var fps) || fps <= 0 ||
            !int.TryParse(args[4], out var bitrate) || bitrate <= 0 ||
            !int.TryParse(args[5], out var seconds) || seconds <= 0 ||
            (args.Length == 9 && (!ushort.TryParse(args[8], out var port) || port == 0)))
        {
            Console.Error.WriteLine("Usage: --live-record <output.mp4> <width> <height> <fps> <kbps> <seconds> " +
                "[auto|auto-product:<model>|<id>] [off|<exact microphone name>] [loopback RTMP port] " +
                "[--encoder <FFmpeg encoder>]");
            return 2;
        }
        var path = Path.GetFullPath(args[0]);
        if (File.Exists(path) || File.Exists(PendingRecordingStore.CreateStagingPath(path)))
            throw new IOException("Live-test recording already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var core = new NativeCore();
        var udid = SelectLiveUsbDevice(core, args.ElementAtOrDefault(6) ?? "auto");
        var caps = await MediaOutputService.ProbeAsync();
        if (!caps.CanRecord) throw new InvalidOperationException(caps.Detail);
        if (encoder is not null)
        {
            if (!caps.H264EncoderCandidates.Contains(encoder, StringComparer.Ordinal))
                throw new InvalidOperationException("The selected FFmpeg build does not offer the requested H.264 encoder.");
            // Exercise exactly this hardware. A fallback would invalidate the comparison.
            caps = caps with { PreferredH264Encoder = encoder, H264EncoderCandidates = [encoder] };
        }
        string? microphone = null;
        if (args.Length >= 8 && args[7] != "off")
        {
            var devices = await MediaOutputMicrophone.EnumerateAsync(caps.FfmpegPath, CancellationToken.None);
            var matches = devices.Where(d => d.Name == args[7]).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("Select one exact microphone name.");
            microphone = matches[0].Id;
        }
        Console.WriteLine($"Encoder: {caps.PreferredH264Encoder}, pinned: {encoder is not null}, recording microphone: {microphone is not null}.");
        var created = core.CreateDeviceSession(udid, 0, 0, 60, playAudio: false, volume: 0);
        if (!created.Success || created.Handle is null) throw new InvalidOperationException(created.Message);
        using var session = created.Handle;
        var recordingDuration = new Stopwatch();
        MediaOutputService CreateOutput()
        {
            var reader = core.CreateOutputReader();
            return new((_, w, h) => reader.GetVideoFrame(session, w, h),
                (_, sequence) => reader.GetAudioPacket(session, sequence));
        }
        try
        {
            var ready = Stopwatch.StartNew();
            while (true)
            {
                var status = core.GetDeviceSessionStatus(session);
                if (status.State == CaptureState.Error) throw new InvalidOperationException(status.Message);
                if (status.State == CaptureState.Streaming && status.VideoFrames >= 5)
                {
                    Console.WriteLine($"Streaming: {status.Width}x{status.Height}, ready={ready.Elapsed.TotalSeconds:F2}s.");
                    break;
                }
                if (ready.Elapsed.TotalSeconds >= 60) throw new TimeoutException("No decoded frames within 60 seconds.");
                await Task.Delay(250);
            }
            await using var outputs = new MediaOutputCoordinator(CreateOutput(), CreateOutput());
            var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            outputs.StatusChanged += (message, failed) =>
            {
                if (failed) failure.TrySetResult(message);
                Console.WriteLine($"Output: {message} (failed={failed})");
            };
            var request = CreateLiveRecordingRequest(path, width, height, fps, bitrate, microphone);
            await outputs.StartAsync(session.RawHandle, request, caps);
            recordingDuration.Start();
            if (args.Length == 9)
            {
                var stream = request with { Kind = MediaOutputKind.Rtmp, MicrophoneDevice = null,
                    Destination = $"rtmp://127.0.0.1:{ushort.Parse(args[8])}/live/test" };
                await outputs.StartAsync(session.RawHandle, stream, caps);
            }
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(1000);
                var status = core.GetDeviceSessionStatus(session);
                Console.WriteLine($"t={elapsed.Elapsed.TotalSeconds:F1}s capture={status.State}, frames={status.VideoFrames}, audio={status.AudioPackets}");
                if (failure.Task.IsCompleted) throw new InvalidOperationException(await failure.Task);
                if (status.State != CaptureState.Streaming || !outputs.IsRecording || (args.Length == 9 && !outputs.IsStreaming))
                    throw new InvalidOperationException("A live output stopped early.");
            }
            if (args.Length == 9)
            {
                await outputs.StopAsync(MediaOutputKind.Rtmp);
                InteractionAssert(outputs.IsRecording && !outputs.IsStreaming, "Stopping RTMP also stopped recording.");
            }
            recordingDuration.Stop();
            await outputs.StopAsync();
            if (failure.Task.IsCompleted) throw new InvalidOperationException(await failure.Task);
            var file = new FileInfo(path);
            InteractionAssert(file.Exists && file.Length > 0, "Missing or empty finalized recording.");
            Console.WriteLine($"Finalized MP4: {file.Length} bytes.");
            Console.WriteLine($"Recording before finalization: {recordingDuration.Elapsed.TotalSeconds:F2}s.");
        }
        finally { core.StopDeviceSession(session); }
        await VerifyRecordingAsync(caps, path, fps, recordingDuration.Elapsed, caps.HasAacEncoder);
        return 0;
    }

    // A truncated MP4 can still be valid, non-empty and finalized with exit code zero.
    private static async Task VerifyRecordingAsync(MediaOutputCapabilities caps, string path, int fps,
        TimeSpan duration, bool expectAudio)
    {
        var start = new ProcessStartInfo(caps.FfmpegPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "-nostdin", "-v", "error", "-xerror", "-progress", "pipe:1",
            "-i", path, "-map", "0:v:0", "-map", expectAudio ? "0:a:0" : "0:a:0?",
            "-fps_mode", "passthrough", "-f", "null", "-" })
            start.ArgumentList.Add(arg);
        using var decoder = Process.Start(start) ?? throw new InvalidOperationException("Could not start the MP4 decoder.");
        try
        {
            var progress = decoder.StandardOutput.ReadToEndAsync();
            await decoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30 + 2.0 * duration.TotalSeconds));
            var last = (await progress).Split('\n').LastOrDefault(line => line.StartsWith("frame=", StringComparison.Ordinal));
            if (decoder.ExitCode != 0 || last is null || !long.TryParse(last.AsSpan(6), out var frames))
                throw new InvalidDataException("Could not decode the recorded tracks.");
            Console.WriteLine($"Decoded {frames} frames at {fps} fps ({(double)frames / fps:F2}s).");
            if (Math.Abs(frames - duration.TotalSeconds * fps) > Math.Max(2, fps * .2))
                throw new InvalidDataException("The MP4 frame count does not match the measured recording duration.");
        }
        finally { if (!decoder.HasExited) decoder.Kill(entireProcessTree: true); }
    }
}
