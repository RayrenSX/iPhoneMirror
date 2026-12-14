using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

internal static class IssueFixMediaTests
{
    internal static async Task RunExplicitAsync(string path)
    {
        Require(RuntimeBinaryIntegrity.IsTrustedFfmpeg(path), "integration FFmpeg must match the pinned hash");
        async Task<string> Probe(string option)
        {
            using var process = Process.Start(new ProcessStartInfo(path)
            {
                ArgumentList = { "-hide_banner", option }, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Require(process.ExitCode == 0, "FFmpeg capability probe failed");
            return await stdout + await stderr;
        }
        var caps = MediaOutputService.CreateCapabilities(path, await Probe("-encoders"),
            await Probe("-protocols"), await Probe("-muxers"));
        // Use the deterministic CPU encoder in a device-free integration test.
        Require(caps.H264EncoderCandidates.Contains("libx264"), "verified runtime needs libx264");
        caps = caps with { PreferredH264Encoder = "libx264", H264EncoderCandidates = ["libx264"] };
        await RunAsync(caps);
        // Reserve distinct ports before either receiver releases its reservation.
        using var firstPort = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var secondPort = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Task BothStreaming(CancellationToken token)
        {
            if (Interlocked.Increment(ref started) == 2) ready.SetResult();
            return ready.Task.WaitAsync(token);
        }
        await Task.WhenAll(
            TestConcurrentSrtRecordingAsync(caps, firstPort, 1, 48, BothStreaming),
            TestConcurrentSrtRecordingAsync(caps, secondPort, 2, 196, BothStreaming));
    }

    private static async Task TestConcurrentSrtRecordingAsync(MediaOutputCapabilities caps, UdpClient reservation,
        ulong device, byte luma, Func<CancellationToken, Task> bothStreaming)
    {
        Require(caps.HasSrt, "verified runtime needs SRT for the loopback integration test");
        var root = Path.Combine(Path.GetTempPath(), "iphoneMirror-parallel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Close();
        var streamPath = Path.Combine(root, "received.ts");
        var recordingPath = Path.Combine(root, "recording.mp4");
        var start = new ProcessStartInfo(caps.FfmpegPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-i",
            $"srt://127.0.0.1:{port}?mode=listener&latency=20", "-c", "copy", "-f", "mpegts", "-y", streamPath })
            start.ArgumentList.Add(argument);
        using var receiver = Process.Start(start)!;
        var errors = receiver.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            while (!IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(p => p.Port == port))
            {
                Require(!receiver.HasExited, "SRT receiver exited before listening");
                await Task.Delay(20, timeout.Token);
            }
            var pixels = new byte[160 * 160 * 3 / 2];
            Array.Fill(pixels, luma, 0, 160 * 160);
            Array.Fill(pixels, (byte)128, 160 * 160, 160 * 160 / 2);
            Nv12VideoFrame Frame(ulong handle, uint width, uint height)
            {
                Require(handle == device, "Frame requested from another device");
                return new(width, height, width, Stopwatch.GetTimestamp(), pixels);
            }
            await using var outputs = new MediaOutputCoordinator(
                new MediaOutputService(Frame, (_, _) => null),
                new MediaOutputService(Frame, (_, _) => null));
            var failures = new List<string>();
            outputs.StatusChanged += (message, failed) => { if (failed) lock (failures) failures.Add(message); };
            await outputs.StartAsync(device, new(MediaOutputKind.Recording, recordingPath, 160, 160, 20, 500), caps, timeout.Token);
            await outputs.StartAsync(device, new(MediaOutputKind.Srt,
                $"srt://127.0.0.1:{port}?mode=caller&latency=20", 160, 160, 20, 500), caps, timeout.Token);
            await bothStreaming(timeout.Token);
            await Task.Delay(2200, timeout.Token);
            await outputs.StopAsync(MediaOutputKind.Recording).WaitAsync(timeout.Token);
            Require(outputs.IsStreaming && !outputs.IsRecording, "real recording stop interrupted SRT");
            Require(TrackDurations(recordingPath)["vide"] > 2, "parallel recording did not finalize");
            await Task.Delay(1200, timeout.Token);
            Require(outputs.IsStreaming && !receiver.HasExited, "SRT stopped when recording finalized");
            await outputs.StopAsync(MediaOutputKind.Srt).WaitAsync(timeout.Token);
            await receiver.WaitForExitAsync(timeout.Token);
            lock (failures) Require(failures.Count == 0, string.Join("; ", failures));
            Require(File.Exists(streamPath) && new FileInfo(streamPath).Length > 0,
                "loopback SRT receiver produced no media");
            // Decode each recording and received stream and verify its source.
            foreach (var path in new[] { recordingPath, streamPath })
            {
                var raw = Path.Combine(root, "frame.yuv");
                await RunFfmpegAsync(caps.FfmpegPath, ["-v", "error", "-i", path,
                    "-map", "0:v:0", "-frames:v", "1", "-pix_fmt", "yuv420p", "-f", "rawvideo", "-y", raw]);
                var decoded = await File.ReadAllBytesAsync(raw);
                Require(decoded.Length == pixels.Length && Math.Abs(decoded[0] - luma) <= 3,
                    $"Wrong picture for device {device} in {Path.GetFileName(path)}");
            }
            Console.WriteLine($"Device {device}: concurrent MP4 and received SRT both decoded with the expected picture.");
        }
        finally
        {
            if (!receiver.HasExited) receiver.Kill(entireProcessTree: true);
            await receiver.WaitForExitAsync();
            _ = await errors; // Receiver may report EOF as an SRT input error.
            foreach (var file in Directory.GetFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    internal static async Task RunAsync(MediaOutputCapabilities capabilities)
    {
        var root = Path.Combine(Path.GetTempPath(), "iphoneMirror-issue-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // A slow first GPU read must not postpone the audio clock by a second.
            var path = Path.Combine(root, "slow-first-frame.mp4");
            var frames = 0;
            await using (var output = new MediaOutputService((_, width, height) =>
            {
                if (Interlocked.Increment(ref frames) == 1) Thread.Sleep(1100);
                return new Nv12VideoFrame(width, height, width, 1,
                    new byte[checked((int)(width * height * 3 / 2))]);
            }, (_, _) => null))
            {
                await output.StartAsync(1, new(MediaOutputKind.Recording, path, 160, 160, 20, 500), capabilities);
                await Task.Delay(3200);
                await output.StopAsync();
            }
            var durations = TrackDurations(path);
            Require(durations["vide"] > 2.8, "slow read shortened video");
            Require(Math.Abs(durations["vide"] - durations["soun"]) < 0.18,
                $"slow-first-frame A/V duration mismatch: {durations["vide"]:F3}/{durations["soun"]:F3}");
            Console.WriteLine($"Slow first frame: video={durations["vide"]:F3}s audio={durations["soun"]:F3}s.");

            // Feed the production mixer with two known tones; replace only the
            // hardware input with a synthetic source, keeping all maps/filters.
            var phone = Path.Combine(root, "phone.pcm");
            var pcm = new byte[48000 * 6 * 4];
            for (var sample = 0; sample < 48000 * 6; ++sample)
            {
                var value = (short)(4000 * Math.Sin(2 * Math.PI * 440 * sample / 48000));
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4, 2), value);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * 4 + 2, 2), value);
            }
            await File.WriteAllBytesAsync(phone, pcm);
            var mixed = Path.Combine(root, "mixed.mp4");
            var args = MediaOutputService.BuildArguments(new(MediaOutputKind.Recording, mixed, 160, 160, 10, 500,
                MicrophoneDevice: "test microphone"), capabilities, phone).ToList();
            var directShow = args.IndexOf("dshow") - 3;
            args.RemoveRange(directShow, 8);
            args.InsertRange(directShow, ["-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=6"]);
            await RunFfmpegAsync(capabilities.FfmpegPath, args, async stream =>
            {
                var frame = new byte[160 * 160 * 3 / 2];
                long written = 0;
                // Model a six-second encoder stall; only real writes count.
                while (written < 60)
                {
                    var plan = MediaOutputService.CalculateVideoWritePlan(TimeSpan.FromSeconds(6), 10, written);
                    Require(plan.FramesWrittenBaseline == written, "unwritten video duration was discarded");
                    for (var i = 0; i < plan.FramesToWrite; ++i)
                    {
                        await stream.WriteAsync(frame);
                        ++written;
                    }
                }
            });
            durations = TrackDurations(mixed);
            Console.WriteLine($"Mixed durations: video={durations["vide"]:F3}s audio={durations["soun"]:F3}s encoder={capabilities.PreferredH264Encoder}.");
            Require(Math.Abs(durations["vide"] - 6) < 0.1, "catch-up lost encoded video time");
            Require(Math.Abs(durations["vide"] - durations["soun"]) < 0.18, "mixed A/V duration mismatch");
            var decoded = Path.Combine(root, "mixed.pcm");
            await RunFfmpegAsync(capabilities.FfmpegPath,
                ["-v", "error", "-i", mixed, "-map", "0:a", "-ac", "1", "-ar", "48000", "-f", "s16le", "-y", decoded]);
            var samples = await File.ReadAllBytesAsync(decoded);
            Require(ToneLevel(samples, 440) > 500, "phone tone missing from mixed recording");
            Require(ToneLevel(samples, 880) > 500, "microphone tone missing from mixed recording");
            Console.WriteLine($"Microphone mix: both tones present; video={durations["vide"]:F3}s audio={durations["soun"]:F3}s; EOF stopped FFmpeg.");
        }
        finally
        {
            foreach (var file in Directory.GetFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static double ToneLevel(byte[] pcm, int frequency)
    {
        double sine = 0, cosine = 0;
        const int count = 48000;
        Require(pcm.Length >= count * 4, "decoded recording is too short");
        for (var i = 0; i < count; ++i)
        {
            var value = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan((count + i) * 2, 2));
            var angle = 2 * Math.PI * frequency * i / count;
            sine += value * Math.Sin(angle);
            cosine += value * Math.Cos(angle);
        }
        return 2 * Math.Sqrt(sine * sine + cosine * cosine) / count;
    }

    private static async Task RunFfmpegAsync(string path, IReadOnlyList<string> args, Func<Stream, Task>? write = null)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (write is not null) await write(process.StandardInput.BaseStream).WaitAsync(timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Require(process.ExitCode == 0, await error);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static Dictionary<string, double> TrackDurations(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var result = new Dictionary<string, double>();
        foreach (var movie in Boxes(bytes, 0, bytes.Length).Where(b => b.Type == "moov"))
        {
        var movieHeader = Boxes(bytes, movie.Start, movie.End).Single(b => b.Type == "mvhd").Start;
        var movieTimescale = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(
            movieHeader + (bytes[movieHeader] == 1 ? 20 : 12), 4));
        foreach (var track in Boxes(bytes, movie.Start, movie.End).Where(b => b.Type == "trak"))
        foreach (var media in Boxes(bytes, track.Start, track.End).Where(b => b.Type == "mdia"))
        {
            var boxes = Boxes(bytes, media.Start, media.End).ToArray();
            var header = Boxes(bytes, track.Start, track.End).Single(b => b.Type == "tkhd").Start;
            var handler = boxes.Single(b => b.Type == "hdlr").Start;
            var version1 = bytes[header] == 1;
            // tkhd measures presentation duration after the edit list, while
            // mdhd may include NVENC's B-frame decoder preroll.
            var duration = version1 ? BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(header + 28, 8))
                : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(header + 20, 4));
            result[Encoding.ASCII.GetString(bytes, handler + 8, 4)] = (double)duration / movieTimescale;
        }
        }
        return result;
    }

    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] bytes, int start, int end)
    {
        while (start + 8 <= end)
        {
            var size = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(start, 4)));
            Require(size >= 8 && start + size <= end, "invalid MP4 test fixture");
            yield return (Encoding.ASCII.GetString(bytes, start + 4, 4), start + 8, start + size);
            start += size;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
