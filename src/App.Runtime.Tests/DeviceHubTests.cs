using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using IPhoneMirror.App.Automation;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Windows;
using IPhoneMirror.App.ViewModels;
using System.Windows;
using System.Windows.Threading;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void Verify(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private static void TestCoreDevicePipe()
    {
        TestCoreDevicePipeAsync().GetAwaiter().GetResult();
        TestLiveCoreDeviceAudioPipeAsync().GetAwaiter().GetResult();
        Console.WriteLine("CoreDevice replay and live audio/video pipes passed, including muted capture and isolated audio failure.");
    }

    private static async Task TestCoreDevicePipeAsync()
    {
        using var core = new NativeCore();
        var session = core.CreateExternalSession("pipe-test-" + Guid.NewGuid().ToString("N"), false, 0);
        Verify(session.Success && session.Handle is not null, session.Message);
        using var handle = session.Handle!;
        await using var feed = new CoreDeviceCaptureFeed(core, handle, null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var producer = new NamedPipeClientStream(".", feed.PipeName, PipeDirection.Out,
            PipeOptions.Asynchronous);
        await producer.ConnectAsync(timeout.Token);

        Task SendAsync(uint kind, uint width, uint height, byte[] payload) =>
            WriteCoreDevicePacketAsync(producer, kind, width, height, payload, timeout.Token);

        const uint smallWidth = 64, smallHeight = 48;
        var largeVideo = new byte[128 * 96 * 3 / 2];
        var smallVideo = Enumerable.Repeat((byte)147, (int)(smallWidth * smallHeight * 3 / 2)).ToArray();
        byte[] largeAudio = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] smallAudio = [9, 10, 11, 12];
        await SendAsync(1, 128, 96, largeVideo);
        await SendAsync(2, 48000, 2, largeAudio);
        await SendAsync(1, smallWidth, smallHeight, smallVideo);
        await SendAsync(1, 128, 96, largeVideo);
        for (var index = 0; index < CoreDeviceCaptureFeed.VideoFramesBeforeBufferShrink; index++)
            await SendAsync(1, smallWidth, smallHeight, smallVideo);
        await SendAsync(2, 48000, 2, smallAudio);
        producer.Dispose();
        await feed.Completion.WaitAsync(timeout.Token);

        var status = core.GetDeviceSessionStatus(handle);
        Verify(status.Width == smallWidth && status.Height == smallHeight &&
            status.VideoFrames == 3UL + CoreDeviceCaptureFeed.VideoFramesBeforeBufferShrink &&
            status.AudioPackets == 2, "The media feed lost an interleaved packet after its payload shrank.");
        var frame = core.GetDeviceOutputNv12Frame(handle, smallWidth, smallHeight);
        Verify(frame is not null && frame.Pixels.SequenceEqual(smallVideo),
            "A smaller video frame included data from the older, larger frame.");
        var firstAudio = core.GetDeviceOutputAudioPacket(handle, 0);
        Verify(firstAudio is not null && firstAudio.Pcm.SequenceEqual(largeAudio),
            "The first audio packet was overwritten by the next pipe read.");
        var secondAudio = core.GetDeviceOutputAudioPacket(handle, firstAudio!.Sequence);
        Verify(secondAudio is not null && secondAudio.Pcm.SequenceEqual(smallAudio),
            "A smaller audio packet included data from the older, larger packet.");
    }

    private static async Task WriteCoreDevicePacketAsync(Stream pipe, uint kind, uint width, uint height,
        byte[] payload, CancellationToken cancellation)
    {
        var header = new byte[28];
        "IMCD"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), kind);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)payload.Length);
        await pipe.WriteAsync(header, cancellation);
        if (payload.Length > 0) await pipe.WriteAsync(payload, cancellation);
    }

    private static async Task TestLiveCoreDeviceAudioPipeAsync()
    {
        using var core = new NativeCore();
        var session = core.CreateExternalSession("live-audio-" + Guid.NewGuid().ToString("N"), false, 0.4);
        Verify(session.Success && session.Handle is not null, session.Message);
        using var handle = session.Handle!;
        await using var feed = new CoreDeviceCaptureFeed(core, handle, null, separateAudio: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var audio = new NamedPipeClientStream(".", feed.AudioPipeName!, PipeDirection.Out, PipeOptions.Asynchronous);
        await audio.ConnectAsync(timeout.Token);
        byte[] pcm = [1, 2, 3, 4, 5, 6, 7, 8];
        await WriteCoreDevicePacketAsync(audio, 2, 48000, 2, pcm, timeout.Token);
        while (core.GetDeviceOutputAudioPacket(handle, 0) is null) await Task.Delay(10, timeout.Token);
        Verify(core.GetDeviceOutputAudioPacket(handle, 0)!.Pcm.SequenceEqual(pcm) && !feed.FirstFrame.IsCompleted,
            "Live PCM must reach recording even with local audio muted, without claiming a first video frame.");
        using var video = new NamedPipeClientStream(".", feed.PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
        await WriteCoreDeviceRecoveryFrameAsync(feed.PipeName, video);
        await feed.FirstFrame.WaitAsync(timeout.Token);
        // A malformed audio record must not be able to disconnect the video session.
        await WriteCoreDevicePacketAsync(audio, 3, 0, 0, [], timeout.Token);
        audio.Dispose();
        await WriteCoreDevicePacketAsync(video, 1, 64, 48, new byte[64 * 48 * 3 / 2], timeout.Token);
        while (core.GetDeviceSessionStatus(handle).VideoFrames != 2) await Task.Delay(10, timeout.Token);
        Verify(!feed.Completion.IsCompleted && core.GetDeviceSessionStatus(handle).Message == "CoreDevice media streaming",
            "An audio failure interrupted the live video feed.");
        video.Dispose();
        await feed.Completion.WaitAsync(timeout.Token);
    }

    private static int RunCoreDeviceReplayTest(string path)
    {
        async Task Test()
        {
            using var core = new NativeCore();
            var session = core.CreateExternalSession("replay-test-" + Guid.NewGuid().ToString("N"), false, 0);
            Verify(session.Success && session.Handle is not null, session.Message);
            using var handle = session.Handle!;
            await using (var feed = new CoreDeviceCaptureFeed(core, handle, null))
            {
                feed.StartReplay(path);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (feed.Frames < 18 && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
                Verify(feed.Frames == 18, "Packaged RTP replay did not deliver all 18 frames: " + feed.Error);
                var status = core.GetDeviceSessionStatus(handle);
                Verify(status.Width == 256 && status.Height == 144 && status.VideoFrames == 18,
                    "Packaged media pipe did not update the native capture geometry/counters.");
                Verify(core.GetDeviceOutputFrame(handle, 0, 0, owned: true) is { Width: 256, Height: 144 },
                    "CoreDevice frame was unavailable to the existing screenshot/recording output path.");
            }
            core.StopDeviceSession(handle);
        }
        Test().GetAwaiter().GetResult();
        Console.WriteLine("Packaged bridge → RTP reassembly → patched decoder → private pipe → native capture → screenshot output passed (18 frames, rotation, no phone).");
        return 0;
    }

    private static int RunCoreDeviceRecoveryTest()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var bindingPath = Path.Combine(Path.GetTempPath(), $"coredevice-recovery-{Guid.NewGuid():N}.json");
        var bindings = new DeviceBindingManager(bindingPath);
        var vm = new MainViewModel(bindings);
        try
        {
            const string udid = "00008150-0000000000000001";
            var device = DeviceViewModel.FromPairedNetwork(new(udid, "Recovery fixture", "iPhone17,1", "27.2"), null);
            vm.Devices.Add(device);
            bindings.CreateProfileFromIdentity(device.Name, DeviceIdentityType.Wired, udid, null);
            var resolver = new DeviceIdentityResolver(bindings);
            var control = (DeviceControlSession)KeyboardCall(vm, "GetOrCreateControl", udid)!;
            control.Binding = resolver.ResolveControlBinding(device, ReverseControlMode.Wireless);
            control.AppleUdid = udid;
            var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
            var core = (NativeCore)KeyboardField(vm, "_core");

            // The explicit bridge can become ready while cancellation is
            // delivered, before any decoder feed exists to retire it.
            var decoderPath = Path.Combine(AppContext.BaseDirectory, "tools", "CoreDevice", "iPhoneMirror.MediaDecoder.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(decoderPath)!);
            var hasDecoder = File.Exists(decoderPath);
            if (!hasDecoder) File.WriteAllBytes(decoderPath, []);
            var pendingBridge = new UsbTouchBridgeHost();
            SetKeyboardField(pendingBridge, "<AllowsScreenStream>k__BackingField", true);
            control.WirelessEnabled = control.WirelessConnected = true;
            control.WirelessTarget = udid;
            control.WirelessBridge = pendingBridge;
            try
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                try { ToolsComplete(vm.StartCoreDeviceMirrorAsync(device, cancelled.Token)); }
                catch (OperationCanceledException) { }
                Verify(control.WirelessBridge is null && !control.WirelessEnabled,
                    "Cancelling before a CoreDevice feed exists left the media-authorized bridge alive.");
            }
            finally
            {
                if (!hasDecoder) File.Delete(decoderPath);
            }

            foreach (var scenario in new[] { "resume", "stop-during-transport", "stop-during-video", "exhausted" })
            {
                var original = new UsbTouchBridgeHost();
                control.WirelessBridge = original;
                control.WirelessEnabled = control.WirelessConnected = true;
                control.WirelessTarget = udid;
                var created = core.CreateExternalSession(udid, false, 0);
                Verify(created.Success && created.Handle is not null, created.Message);
                var handle = created.Handle!;
                var originalHandle = handle.RawHandle;
                var state = new DeviceCaptureState { Udid = udid };
                sessions.Set(state);
                sessions.SetHandle(state, handle);
                var feed = (CoreDeviceCaptureFeed)KeyboardCall(vm, "CreateCoreDeviceFeed", device, handle, original, control)!;
                state.ExternalCapture = feed;

                using var fixtureOutput = new MemoryStream();
                using var writer = new StreamWriter(fixtureOutput, leaveOpen: true);
                var replacement = new UsbTouchBridgeHost();
                var wire = (DirectUsbInputBridge)KeyboardField(replacement, "_bridge");
                SetKeyboardField(wire, "_stdin", writer);
                SetKeyboardField(wire, "<IsReady>k__BackingField", true);
                SetKeyboardField(wire, "<SupportsDeviceHub>k__BackingField", true);
                SetKeyboardField(wire, "<AuthMode>k__BackingField", "mediastream");
                var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = control.WirelessOperation.RunAsync(async token =>
                {
                    await recovery.Task.WaitAsync(token);
                    if (scenario != "exhausted") control.WirelessBridge = replacement;
                });
                var observed = (Task)KeyboardCall(vm, "ObserveCoreDeviceMirrorAsync", device, handle, feed, original, control, 0L)!;
                ToolsComplete(WriteCoreDeviceRecoveryFrameAsync(feed.PipeName));
                ToolsComplete(feed.Completion);
                ToolsPump();
                var interrupted = core.GetDeviceSessionStatus(handle);
                Verify(feed.IsRecovering && !observed.IsCompleted && handle.RawHandle == originalHandle &&
                    state.HasSession && interrupted.VideoFrames == 1 && interrupted.Message == "CoreDevice reconnecting" &&
                    core.GetDeviceOutputNv12Frame(handle, 64, 48) is { Width: 64, Height: 48 },
                    "Losing the original video pipe discarded the native capture while wireless recovery was pending.");

                if (scenario == "stop-during-transport")
                {
                    ToolsComplete(vm.StopDeviceSessionAsync(udid, originalHandle));
                    ToolsComplete(observed);
                    Verify(pending.IsCompleted && !state.HasSession && !control.WirelessEnabled && fixtureOutput.Length == 0,
                        "Stopping while the bridge recovered left a pending automatic restart.");
                    continue;
                }

                recovery.SetResult();
                ToolsComplete(pending);
                if (scenario == "exhausted")
                {
                    ToolsComplete(observed);
                    Verify(!state.HasSession && !control.WirelessEnabled && fixtureOutput.Length == 0,
                        "Exhausted wireless recovery left the capture or bridge active.");
                    continue;
                }
                var started = System.Diagnostics.Stopwatch.StartNew();
                while (fixtureOutput.Length == 0 && started.Elapsed < TimeSpan.FromSeconds(5)) ToolsPump();
                var packet = fixtureOutput.ToArray();
                Verify(packet.Length > 4, "No replacement mirror start was sent.");
                using var request = JsonDocument.Parse(packet.AsMemory(4, BitConverter.ToInt32(packet)));
                var message = request.RootElement;
                var newFeed = (CoreDeviceCaptureFeed)state.ExternalCapture!;
                Verify(message.GetProperty("action").GetString() == "mirror_start" &&
                    message.GetProperty("arguments").GetProperty("pipe").GetString() == newFeed.PipeName &&
                    message.GetProperty("arguments").GetProperty("audioPipe").GetString() == newFeed.PipeName + ".audio" &&
                    !ReferenceEquals(newFeed, feed) && handle.RawHandle == originalHandle &&
                    ReferenceEquals(control.WirelessBridge, replacement),
                    "Restoring the wireless bridge did not attach the replacement pipe to the same capture.");

                if (scenario == "stop-during-video")
                {
                    var stopping = vm.StopDeviceSessionAsync(udid, originalHandle);
                    ToolsPump();
                    Verify(newFeed.ProducerCancellation.IsCancellationRequested,
                        "Stopping did not cancel the replacement producer.");
                    KeyboardCall(wire, "CancelDeviceHub");
                    ToolsComplete(stopping);
                }
                else
                {
                    KeyboardCall(wire, "CompleteDeviceHub", JsonSerializer.SerializeToElement(new
                    {
                        requestId = message.GetProperty("requestId").GetString(),
                        generation = message.GetProperty("generation").GetInt64(),
                        success = true, result = new { }
                    }));
                    // Dispose the client only after the assertions, so this case does not simulate a second outage.
                    using var producer = new NamedPipeClientStream(".", newFeed.PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                    ToolsComplete(WriteCoreDeviceRecoveryFrameAsync(newFeed.PipeName, producer));
                    ToolsComplete(observed);
                    var status = core.GetDeviceSessionStatus(handle);
                    Verify(state.HasSession && status.VideoFrames == 2 && status.Message == "CoreDevice media streaming",
                        "The second pipe did not resume frames on the existing native capture.");
                    ToolsComplete(vm.StopDeviceSessionAsync(udid, originalHandle));
                }
                ToolsComplete(observed);
                Verify(!state.HasSession && !control.WirelessEnabled, "Stopping left the capture or bridge enabled.");
            }
            Console.WriteLine("CoreDevice preserved the preview on recovery and cleaned up on Stop or exhausted recovery.");
            return 0;
        }
        finally
        {
            ToolsComplete(vm.ShutdownAsync());
            File.Delete(bindingPath);
            app.Shutdown();
        }
    }

    private static async Task WriteCoreDeviceRecoveryFrameAsync(string pipeName, NamedPipeClientStream? connected = null)
    {
        using var owned = connected is null ? new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous) : null;
        var producer = connected ?? owned!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await producer.ConnectAsync(timeout.Token);
        var frame = new byte[28 + 64 * 48 * 3 / 2];
        "IMCD"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), 64);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16), (uint)(frame.Length - 28));
        await producer.WriteAsync(frame, timeout.Token);
    }

    private static async Task TestDeviceHubApiAsync()
    {
        var ownership = new AutomationOwnership();
        var backend = new AutomationTestBackend(ownership);
        var launches = 0;
        var hubCalls = new Dictionary<string, int>();
        string? uploadPath = null;
        backend.Hub = (action, args, guard, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (!guard()) throw new OperationCanceledException();
            if (action == "launch") launches++;
            hubCalls[action] = hubCalls.GetValueOrDefault(action) + 1;
            if (action is "install_app" or "install_profile")
            {
                uploadPath = JsonSerializer.SerializeToElement(args).GetProperty("path").GetString();
                Verify(System.IO.File.Exists(uploadPath) && System.IO.File.ReadAllText(uploadPath!) == "test-package",
                    "Upload was not staged completely before installation.");
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { action, running = true, apps = new[] { new { bundleId = "com.apple.Preferences", name = "Settings" } } }));
        };
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var service = new AutomationService(backend, ownership, new DeviceInputService());
        var management = "";
        await using var host = new AutomationApiHost(service, (action, _, audio, _) =>
        { management = action + ":" + audio; return Task.FromResult<object>(new { started = true }); });
        await host.StartAsync(new AutomationSettings { Enabled = true, Port = port }, new string('A', 64));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        Verify((await http.GetAsync("/api/v1/devices/a/apps")).StatusCode == HttpStatusCode.Unauthorized, "Hub bypassed API authentication.");
        http.DefaultRequestHeaders.Add("X-API-Key", new string('A', 64));
        Verify((await http.GetAsync("/api/v1/devices/a/apps")).IsSuccessStatusCode, "App enumeration failed.");
        Verify((await http.GetAsync("/api/v1/devices/a/coredevice/status")).StatusCode == HttpStatusCode.NotFound, "Removed native-media endpoints must not be advertised or accepted.");
        var catalog = await (await http.GetAsync("/api/v1/hub/actions")).Content.ReadFromJsonAsync<JsonElement>();
        var actions = catalog.GetProperty("actions");
        Verify(actions.EnumerateObject().Count() == 26 && !actions.TryGetProperty("install_app", out _) && !actions.TryGetProperty("upload_file", out _) && !actions.TryGetProperty("delete_file", out _) &&
            actions.GetProperty("standby_state").GetProperty("readOnly").GetBoolean() &&
            actions.GetProperty("get_settings").GetProperty("readOnly").GetBoolean() &&
            !actions.GetProperty("restart_with_metal_hud").GetProperty("readOnly").GetBoolean(), "Public action catalog exposes private host paths or wrong policy.");
        foreach (var action in DeviceHubContract.Actions.Where(p => p.Value.Public && p.Key != "launch"))
        {
            var before = hubCalls.GetValueOrDefault(action.Key);
            object args = action.Key is "get_app_icon" or "uninstall_app" or "restart_with_metal_hud"
                ? new { bundleId = "com.apple.Preferences" } : new { };
            var response = await http.PostAsJsonAsync("/api/v1/devices/a/hub/" + action.Key, args);
            Verify(action.Value.ReadOnly ? response.IsSuccessStatusCode : response.StatusCode == HttpStatusCode.Conflict,
                "Device Hub action bypassed its read/control admission: " + action.Key);
            Verify(hubCalls.GetValueOrDefault(action.Key) - before == (action.Value.ReadOnly ? 1 : 0),
                "An unleased mutation reached the bridge: " + action.Key);
        }
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/install_app", new { path = "C:/private.ipa" })).StatusCode == HttpStatusCode.UnprocessableEntity,
            "Generic Hub API accepted a server-side install path.");
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/upload_file", new { sourcePath = "C:/private.txt" })).StatusCode == HttpStatusCode.UnprocessableEntity &&
            !hubCalls.ContainsKey("upload_file"), "Generic Hub API accepted a host file path for import.");
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/delete_file", new { root = "media", path = "private.txt" })).StatusCode == HttpStatusCode.UnprocessableEntity &&
            !hubCalls.ContainsKey("delete_file"), "Generic Hub API accepted a private file deletion action.");
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/erase", new { })).StatusCode == HttpStatusCode.UnprocessableEntity,
            "An unknown device action was admitted.");
        var launch = new { bundleId = "com.apple.Preferences" };
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/apps/launch", launch)).StatusCode == HttpStatusCode.Conflict && launches == 0,
            "App launch bypassed exclusive control.");
        var acquire = await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { });
        var token = (await acquire.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionToken").GetString();
        http.DefaultRequestHeaders.Add("X-Control-Session", token);
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/apps/launch", launch)).IsSuccessStatusCode && launches == 1,
            "Leased launch was not dispatched once.");
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/apps/launch", new { bundleId = "bad/id" })).StatusCode == HttpStatusCode.UnprocessableEntity,
            "An invalid app identity reached the bridge.");
        foreach (var action in DeviceHubContract.Actions.Where(p => p.Value.Public && !p.Value.ReadOnly && p.Key != "launch"))
        {
            object args = action.Key is "uninstall_app" or "restart_with_metal_hud"
                ? new { bundleId = "com.apple.Preferences" } : new { };
            Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/" + action.Key, args)).IsSuccessStatusCode &&
                hubCalls.GetValueOrDefault(action.Key) == 1, "A leased mutation was not dispatched exactly once: " + action.Key);
        }
        foreach (var invalidRestart in new object[] { new { }, new { bundleId = "bad/id" },
            new { bundleId = "com.apple.Preferences", environment = new { MTL_HUD_ENABLED = "0" } } })
        {
            var response = await http.PostAsJsonAsync("/api/v1/devices/a/hub/restart_with_metal_hud", invalidRestart);
            Verify(response.StatusCode == HttpStatusCode.UnprocessableEntity && hubCalls["restart_with_metal_hud"] == 1,
                "A malformed Metal HUD restart reached the bridge.");
        }
        foreach (var (kind, fileName) in new[] { ("apps", "../../test.ipa"), ("profiles", "test.mobileprovision"), ("profiles", "test.mobileconfig") })
        {
            using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/v1/devices/a/" + kind + "/install")
            { Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("test-package")) };
            upload.Content.Headers.ContentType = new("application/octet-stream");
            upload.Headers.Add("X-File-Name", fileName);
            Verify((await http.SendAsync(upload)).IsSuccessStatusCode, "Package upload/install failed.");
            Verify(uploadPath is not null && !System.IO.File.Exists(uploadPath) &&
                System.IO.Path.GetDirectoryName(uploadPath)!.EndsWith("HubUploads"), "Upload path escaped staging or was not removed after completion.");
        }
        using (var invalid = new HttpRequestMessage(HttpMethod.Post, "/api/v1/devices/a/apps/install")
        { Content = new ByteArrayContent([1, 2, 3]) })
        {
            invalid.Content.Headers.ContentType = new("application/octet-stream");
            invalid.Headers.Add("X-File-Name", "test.exe");
            var before = hubCalls.GetValueOrDefault("install_app");
            Verify((await http.SendAsync(invalid)).StatusCode == HttpStatusCode.UnprocessableEntity &&
                hubCalls.GetValueOrDefault("install_app") == before, "An invalid upload reached the bridge.");
        }
        backend.Generation++;
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/apps/launch", launch)).StatusCode == HttpStatusCode.Conflict && launches == 1,
            "Old control generation launched an app.");
        await http.PostAsync("/api/v1/devices/a/control/release", null);
        http.DefaultRequestHeaders.Remove("X-Control-Session");
        await host.StopAsync();
        await host.StartAsync(new AutomationSettings { Enabled = true, Port = port, Permissions = ["device.read"] }, new string('A', 64));
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/get_settings", new { })).IsSuccessStatusCode,
            "Read-only credentials could not inspect phone settings.");
        Verify((await http.PostAsJsonAsync("/api/v1/devices/a/hub/set_setting", new { key = "voiceOver", value = true })).StatusCode == HttpStatusCode.Forbidden,
            "Read-only credentials changed a phone setting.");
    }

    private static async Task TestDeviceHubCorrelationAsync()
    {
        using var bytes = new System.IO.MemoryStream();
        using var writer = new System.IO.StreamWriter(bytes, leaveOpen: true);
        var bridge = new DirectUsbInputBridge();
        SetKeyboardField(bridge, "_stdin", writer);
        SetKeyboardField(bridge, "<IsReady>k__BackingField", true);
        SetKeyboardField(bridge, "<SupportsDeviceHub>k__BackingField", true);
        var pending = bridge.DeviceHubAsync("apps", null, () => true, default);
        var packet = bytes.ToArray();
        var request = JsonDocument.Parse(packet.AsMemory(4, BitConverter.ToInt32(packet))).RootElement;
        var id = request.GetProperty("requestId").GetString();
        var generation = request.GetProperty("generation").GetInt64();
        void Reply(long gen) => KeyboardCall(bridge, "CompleteDeviceHub",
            JsonSerializer.SerializeToElement(new { requestId = id, generation = gen, success = true, result = new { apps = Array.Empty<object>() } }));
        Reply(generation + 1);
        Verify(!pending.IsCompleted, "An obsolete bridge generation completed a Hub request.");
        Reply(generation);
        Verify((await pending).GetProperty("apps").GetArrayLength() == 0, "Hub lost correlated response data.");
        var disconnected = bridge.DeviceHubAsync("device_info", null, () => true, default);
        KeyboardCall(bridge, "CancelDeviceHub");
        try { await disconnected; throw new InvalidOperationException("Hub request survived disconnect."); }
        catch (AutomationException error) when (error.Code == "SESSION_CHANGED") { }
    }
}
