using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunAutomaticUsbMirroringTests()
    {
        VerifyUsbHealthAndInventory();
        var clock = new UsbMirroringTestClock();
        var mirroring = new UsbAutoMirroring(clock);
        InteractionAssert(!new UpdateSettings().UsbAutoMirroring &&
            new UpdateSettings { UsbAutoMirroring = true }.Clone().UsbAutoMirroring,
            "Automatic USB mirroring must default to off and survive settings cloning.");
        InteractionAssert(!new UpdateSettings().UsbAutoVirtualCamera &&
            new UpdateSettings { UsbAutoVirtualCamera = true }.Clone().UsbAutoVirtualCamera,
            "Automatic camera output must be opt-in and persist.");
        using var firstHandle = new NativeSessionHandle(77, ownsHandle: false);
        using var replacement = new NativeSessionHandle(77, ownsHandle: false);
        var source = new DeviceCaptureState { Udid = "wired", Handle = firstHandle };
        var video = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 640, Height = 480 };
        InteractionAssert(!MainViewModel.ClaimUsbCameraStart(source, default) &&
            MainViewModel.ClaimUsbCameraStart(source, video) && !MainViewModel.ClaimUsbCameraStart(source, video),
            "Start only on the first usable video status and honor a manual camera stop.");
        source.Handle = replacement;
        InteractionAssert(MainViewModel.ClaimUsbCameraStart(source, video), "A reconnected device must be eligible again.");
        var flow = new UsbAudioFlow(clock);
        video.AudioPackets = 8;
        flow.Observe(firstHandle, video);
        clock.Advance(5);
        flow.Observe(firstHandle, video);
        InteractionAssert(!flow.Interrupted(firstHandle), "A static frame alone is not an audio interruption.");
        video.VideoFrames++;
        flow.Observe(firstHandle, video);
        InteractionAssert(flow.Interrupted(firstHandle) && !flow.Interrupted(replacement),
            "An audio interruption must stay with the original USB session.");
        video.AudioPackets++;
        flow.Observe(firstHandle, video);
        InteractionAssert(!flow.Interrupted(firstHandle), "Audio recovery must clear the hint.");
        const string phone = "wired-iphone";
        const string tablet = "wired-ipad";
        mirroring.UpdateConnectedDevices([phone, tablet]);
        InteractionAssert(mirroring.TryBegin(phone) && !mirroring.TryBegin(phone),
            "A newly connected phone should start once before retry backoff.");
        clock.Advance(1);
        InteractionAssert(!mirroring.TryBegin(phone), "A USB retry ignored its backoff.");
        clock.Advance(1);
        InteractionAssert(mirroring.TryBegin(phone), "A transient interruption did not permit retry.");
        clock.Advance(10);
        mirroring.RecordFailure(phone);
        InteractionAssert(!mirroring.TryBegin(phone), "A long startup failure did not use backoff after the failure.");
        mirroring.Stop(phone);
        mirroring.UpdateConnectedDevices([phone.ToUpperInvariant(), tablet]);
        clock.Advance(60);
        InteractionAssert(!mirroring.TryBegin(phone) && mirroring.TryBegin(tablet),
            "A manual stop must suppress only the same device while it remains plugged in.");
        mirroring.UpdateConnectedDevices([tablet]);
        mirroring.UpdateConnectedDevices([phone, tablet]);
        InteractionAssert(mirroring.TryBegin(phone), "Reconnecting a manually stopped phone must rearm it.");
        for (var i = 1; i < UsbAutoMirroring.MaximumAttempts; i++)
        {
            clock.Advance(60);
            InteractionAssert(mirroring.TryBegin(phone), "The retry budget expired early.");
        }
        clock.Advance(60);
        InteractionAssert(!mirroring.TryBegin(phone), "An unavailable source restarted indefinitely.");
        mirroring.Observe(phone, true);
        clock.Advance(4);
        mirroring.Observe(phone, false);
        InteractionAssert(!mirroring.CanRetry(phone), "A brief video burst reset the retry budget.");
        mirroring.Observe(phone, true);
        clock.Advance(11);
        mirroring.Observe(phone, true);
        InteractionAssert(mirroring.TryBegin(phone), "Stable video did not reset the retry budget.");
        Console.WriteLine("Automatic USB mirroring passed: insertion, retry backoff, manual stop, reconnect and retry limits.");
        return 0;
    }

    private static void VerifyUsbHealthAndInventory()
    {
        var settings = new UpdateSettings { UsbAutoPreview = true, UsbHealthMonitoring = false }.Clone();
        InteractionAssert(!new UpdateSettings().UsbAutoPreview && new UpdateSettings().UsbHealthMonitoring &&
            settings.UsbAutoPreview && !settings.UsbHealthMonitoring, "USB defaults or cloned preferences changed.");
        var sample = UsbBatterySample.Parse("""{"event":"usb_health","percent":67,"charging":true,"celsius":null}""");
        InteractionAssert(sample == new UsbBatterySample(67, true, null) &&
            UsbBatterySample.Parse("""{"event":"usb_health","percent":150,"charging":false,"celsius":-1}""") is null,
            "Unavailable sensors must stay unavailable.");
        var alerts = new UsbBatteryAlerts();
        InteractionAssert(!alerts.Observe(new(10, true, null)) && alerts.Observe(new(20, false, null)) &&
            !alerts.Observe(new(21, false, null)) && !alerts.Observe(new(20, false, null)) &&
            alerts.Observe(new(10, false, null)) && !alerts.Observe(new(10, false, null)),
            "Low battery notification should only repeat on escalation.");
        InteractionAssert(alerts.Observe(new(80, true, 40)) && alerts.Low == 0 &&
            !alerts.Observe(new(null, null, 39.9)) && !alerts.Observe(new(null, null, 40)) &&
            alerts.Observe(new(null, null, 45)) && !alerts.Observe(new(null, null, 38)) &&
            alerts.Observe(new(null, null, 41)), "Temperature escalation and recovery failed.");
        var clock = new UsbMirroringTestClock();
        var changes = new UsbInventoryChanges(clock);
        const string path = @"\\?\usb#vid_05ac&pid_12a8#111122223333444455556666#{guid}";
        changes.Signal(path.Replace("05ac", "0800"), true);
        clock.Advance(5);
        InteractionAssert(changes.DueRevision == 0, "Unrelated USB hardware triggered a scan.");
        changes.Signal(path, true);
        InteractionAssert(changes.DueRevision == 0, "Plug events must be coalesced.");
        clock.Advance(2);
        var revision = changes.DueRevision;
        InteractionAssert(revision != 0, "Arrival was ignored.");
        changes.Complete(revision, []);
        clock.Advance(3);
        InteractionAssert(changes.DueRevision == revision, "Late Apple device readiness was ignored.");
        NativeDeviceInfo phone = new() { Udid = "11112222-3333444455556666", UsbConnected = 1, State = ConnectionState.Ready };
        changes.Complete(revision, [phone]);
        clock.Advance(12);
        InteractionAssert(changes.DueRevision == 0, "A ready device caused extra scans.");
        changes.Signal(path, false);
        clock.Advance(2);
        changes.Complete(revision, []);
        InteractionAssert(changes.DueRevision != 0, "A stale scan swallowed a newer removal.");
        changes.Complete(changes.DueRevision, []);
        clock.Advance(12);
        InteractionAssert(changes.DueRevision == 0, "A removal caused extra scans.");
    }

    private sealed class UsbMirroringTestClock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _time;
        internal void Advance(int seconds) => _time += seconds;
    }

    private static int RunAutomaticUsbMirroringLive(string? cameraProbe = null)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        WaitReviewTask(Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task);
        var isolated = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"usb-live-{Guid.NewGuid():N}.json");
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(isolated));
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var window = CreateWorkspaceTestWindow(app);
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        var previews = (MultiDevicePreviewManager)KeyboardField(window, "_secondaryMirrors");
        Windows.NativePreviewWindow? preview = null;
        var opens = 0;
        previews.PreviewCreated += opened => { preview = opened; opens++; };
        app.IsUiPreviewMode = false;
        app.UpdateSettings.UsbAutoPreview = true;
        app.UpdateSettings.UsbHealthMonitoring = true;
        var core = (NativeCore)KeyboardField(vm, "_core");
        var camera = (VirtualCameraService)KeyboardField(vm, "_virtualCamera");
        InteractionAssert(core.GetDevices().Count(device => device.UsbConnected != 0 &&
            device.State == ConnectionState.Ready) == 1, "Connect one ready USB device for the live test.");
        app.UpdateSettings.UsbAutoMirroring = true;
        ulong interrupted = 0;
        SetKeyboardField(vm, "_captureStatusReader", (Func<NativeSessionHandle, NativeCaptureStatus>)(handle =>
        {
            if (handle.RawHandle == Volatile.Read(ref interrupted))
                return new NativeCaptureStatus
                {
                    State = CaptureState.Error,
                    FailureKind = CaptureFailureKind.Timeout,
                    FailureStage = CaptureFailureStage.VideoStream,
                    Message = "Simulated loss while the USB device remains connected",
                };
            return core.GetDeviceSessionStatus(handle);
        }));

        Task Refresh() => (Task)KeyboardCall(vm, "RefreshDevicesAsync", false, false)!;
        async Task WaitForVideoAsync(ulong previousHandle)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Refresh();
                if (vm.CurrentSessionHandle != 0 && vm.CurrentSessionHandle != previousHandle &&
                    (NativeCaptureStatus?)KeyboardField(vm, "_lastCaptureStatus") is
                        { State: CaptureState.Streaming, VideoFrames: >= 5 }) return;
                await Task.Delay(500);
            }
            throw new InvalidOperationException("Automatic USB mirroring did not receive decoded video.");
        }

        async Task VerifyAsync()
        {
            await WaitForVideoAsync(0);
            var first = vm.CurrentSessionHandle;
            await Task.Delay(700);
            InteractionAssert(preview?.SessionHandle == first && opens == 1, "The USB window did not open exactly once.");
            vm.RefreshUsbHealthCommand.Execute(null);
            var elapsed = Stopwatch.StartNew();
            while (KeyboardField(vm, "_batteryRequest") is not null && elapsed.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(200);
            Console.WriteLine($"Live USB battery: {vm.UsbHealthText}");
            InteractionAssert(KeyboardField(vm, "_batterySample") is UsbBatterySample { Percent: not null },
                "No battery reading while mirroring.");
            vm.UsbChanges.Signal(@"\\?\USB#VID_05AC&PID_12A8#test#{guid}", true);
            await Task.Delay(1100);
            await Refresh();
            InteractionAssert(vm.CurrentSessionHandle == first && preview?.SessionHandle == first && opens == 1,
                "A USB inventory change disturbed the active session.");
            Console.WriteLine("USB preview opened and an injected USB arrival preserved the live video session.");
            Process? probe = null;
            Task<string>? probeOutput = null;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveCamera(string message, bool failed)
            {
                if (!failed && message == "VirtualCameraWaitingForSource") waiting.TrySetResult();
            }
            if (cameraProbe is not null)
            {
                camera.StatusChanged += ObserveCamera;
                var started = await vm.StartVirtualCameraAsync(320, 480, 30);
                InteractionAssert(started.Success, started.Message);
                probe = Process.Start(new ProcessStartInfo(cameraProbe, "900 rgb32")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                })!;
                probeOutput = probe.StandardOutput.ReadToEndAsync();
                await Task.Delay(1000);
            }
            Volatile.Write(ref interrupted, first);
            try
            {
                await WaitForVideoAsync(first);
                await Task.Delay(500);
                InteractionAssert(preview?.SessionHandle == vm.CurrentSessionHandle && previews.IsOpen(vm.SelectedDevice),
                    "The independent window did not follow reconnection.");
                if (probe is not null)
                {
                    await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    InteractionAssert(camera.IsRunning && camera.SessionHandle == vm.CurrentSessionHandle,
                        "The registered camera did not follow the replacement USB session.");
                    var recovered = Stopwatch.StartNew();
                    while (camera.IsShowingPlaceholder && recovered.Elapsed < TimeSpan.FromSeconds(4))
                        await Task.Delay(100);
                    InteractionAssert(!camera.IsShowingPlaceholder, "The registered camera stayed on the waiting screen.");
                    await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
                    var sampleReport = await probeOutput!;
                    Console.WriteLine(sampleReport);
                    InteractionAssert(probe.ExitCode == 0, "Windows Frame Server did not deliver continuous non-black samples.");
                }
            }
            finally
            {
                if (probe is { HasExited: false }) probe.Kill();
                probe?.Dispose();
                camera.StatusChanged -= ObserveCamera;
            }
            await (Task)KeyboardCall(vm, "StopAsync")!;
            for (var poll = 0; poll < 3; poll++)
            {
                await Refresh();
                InteractionAssert(vm.CurrentSessionHandle == 0, "Manual stop immediately restarted the device.");
            }
        }

        try
        {
            WaitReviewTask(VerifyAsync(), TimeSpan.FromMinutes(4));
            Console.WriteLine("Live USB passed: automatically decoded video, recovered to a new native session after simulated loss and stayed stopped on request.");
            return 0;
        }
        finally
        {
            previews.Dispose();
            app.IsUiPreviewMode = true;
            CloseWorkspaceTestWindow(window, TimeSpan.FromSeconds(60));
            System.IO.File.Delete(isolated);
            app.Shutdown();
        }
    }
}
