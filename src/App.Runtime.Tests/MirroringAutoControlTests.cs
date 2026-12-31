using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunMirroringAutoControlTests(string output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var store = new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json"));
        SetKeyboardField(app, "_settingsStore", store);
        store.Save(app.UpdateSettings);
        var vm = new MainViewModel();
        TestSessionNotifications(vm);
        var sessions = new DeviceSessionManager(_ => { }, _ => { });
        SetKeyboardField(vm, "_sessions", sessions);
        var bindings = new DeviceBindingManager(Path.Combine(Path.GetFullPath(output), $"bindings-{Guid.NewGuid():N}.json"));
        SetKeyboardField(vm, "_reverseBindings", bindings);
        SetKeyboardField(vm, "_identityResolver", new DeviceIdentityResolver(bindings));
        using var handle = new NativeSessionHandle(801, ownsHandle: false);
        using var replacement = new NativeSessionHandle(802, ownsHandle: false);
        var state = new DeviceCaptureState { Udid = "auto-control-phone", Handle = handle };
        var streaming = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 720, Height = 1280 };
        sessions.Set(state);
        vm.Devices.Add(DeviceViewModel.FromNative(new NativeDeviceInfo
        { Udid = state.Udid, Name = "Auto control phone", State = ConnectionState.Ready }));
        var controls = (Dictionary<string, DeviceControlSession>)KeyboardField(vm, "_deviceControls");
        void Observe(NativeCaptureStatus status)
        {
            KeyboardCall(vm, "ObserveMirroringVideo", state, status);
            KeyboardCall(vm, "TryStartMirroringControl", state, status);
        }
        try
        {
            var tablet = DeviceViewModel.FromNative(new NativeDeviceInfo
                { Udid = state.Udid, ProductType = "iPad13,16", State = ConnectionState.Ready });
            var defaults = DeviceControlPreferences.FromLegacy(new UpdateSettings());
            var testCore = (NativeCore)KeyboardField(vm, "_core");
            using var orientationSession = testCore.CreateExternalSession("orientation-metadata", false, 0).Handle!;
            var video = new byte[120 * 160 * 3 / 2];
            foreach (var (kind, turn) in new[] { (5u, 0), (8u, 1), (6u, 2), (7u, 3) })
            {
                testCore.PushExternalFrame(orientationSession, kind, 120, 160, video);
                var orientation = NativeCore.GetFrameOrientation(orientationSession.RawHandle);
                InteractionAssert(orientation == turn, "Native iPad frame orientation was lost.");
                var axes = defaults.ForTabletFrame(orientation);
                var (width, height) = turn % 2 == 0 ? (1640u, 2360u) : (2360u, 1640u);
                var actual = BluetoothMouseOrientationMapper.MapNormalized(.27, .68, width, height, 0,
                    (BluetoothMouseDirection)axes.PortraitDirection, (BluetoothMouseDirection)axes.LandscapeDirection,
                    axes.ReverseHorizontal, axes.ReverseVertical);
                InteractionAssert(actual == BluetoothMouseOrientationMapper.ApplyAbsoluteQuarterTurn(.27, .68, turn),
                    $"Incorrect tablet contact for rotation {turn}.");
            }
            testCore.PushExternalFrame(orientationSession, 1, 120, 160, video);
            InteractionAssert(NativeCore.GetFrameOrientation(orientationSession.RawHandle) is null,
                "A frame without orientation reused an earlier tablet direction.");
            var calibrated = defaults with { PortraitDirection = 1, LandscapeDirection = 2, ReverseVertical = true };
            InteractionAssert(defaults.ForTabletFrame(null) == defaults && calibrated.ForTabletFrame(1) == calibrated &&
                calibrated.ForTabletFrame(2) == calibrated, "Tablet orientation overwrote manual calibration.");
            SetKeyboardField(vm, "_selectedDevice", tablet);
            state.SourceGeometry = (2360, 1640);
            var oldOrientation = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 2360, Height = 1640 };
            var gesture = vm.CaptureNavigationGuard(state.Udid);
            vm.ObserveRenderedPanel(tablet, replacement.RawHandle, 1640, 2360);
            InteractionAssert(gesture() && state.SourceGeometry == (2360u, 1640u),
                "An old session's frame changed the selected iPad.");
            vm.ObserveRenderedPanel(tablet, handle.RawHandle, 1640, 2360);
            InteractionAssert(!gesture() && vm.SourceVideoWidth == 1640 && vm.SourceVideoHeight == 2360 &&
                vm.Resolution == "1640×2360" && state.SourceGeometry == (1640u, 2360u),
                "Rotation did not update preview statistics and retire the old gesture before polling.");
            MainViewModel.KeepNewerPanel(state, 0, ref oldOrientation);
            InteractionAssert((oldOrientation.Width, oldOrientation.Height) == state.SourceGeometry,
                "A stale poll undid the rendered iPad orientation.");
            SetKeyboardField(vm, "_selectedDevice", null);
            vm.ObserveRenderedPanel(tablet, handle.RawHandle, 2360, 1640);
            InteractionAssert(vm.SourceVideoWidth == 1640 && state.SourceGeometry == (2360u, 1640u) && !gesture(),
                "Background iPad rotation changed the main selection or resumed an invalid gesture.");
            Console.WriteLine("PASS iPad rotation updates geometry, resolution and input guards before the next poll.");
            var duo = DeviceViewModel.FromNative(new NativeDeviceInfo
                { Udid = state.Udid, ProductType = "iPhone19,4", State = ConnectionState.Ready });
            (uint, uint) PreviewSize() => ((uint, uint))KeyboardCall(vm, "CoreDeviceControlPreviewSize", duo)!;
            state.SourceGeometry = (2880, 2026);
            state.SourceGeometry = (2880, 2880);
            InteractionAssert(PreviewSize() == (2880u, 2026u) && state.SourceGeometry == (2880u, 2880u),
                "Reconnecting during a movie must retain the inner panel without modifying the video canvas.");
            vm.ObserveRenderedPanel(duo, replacement.RawHandle, 1980, 2880);
            InteractionAssert(PreviewSize() == (2880u, 2026u), "A stale renderer cannot switch panels.");
            vm.ObserveRenderedPanel(duo, handle.RawHandle, 1980, 2880);
            InteractionAssert(PreviewSize() == (1980u, 2880u), "A fold must reach control before the next poll.");
            var oldPoll = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 2880, Height = 2026 };
            MainViewModel.KeepNewerPanel(state, 0, ref oldPoll);
            InteractionAssert((oldPoll.Width, oldPoll.Height) == (1980u, 2880u),
                "An in-flight status poll cannot undo the renderer's fold notification.");
            SetKeyboardField(vm, "_selectedDevice", duo);
            KeyboardCall(vm, "ApplyCachedCaptureStatus", new NativeCaptureStatus
                { State = CaptureState.Streaming, Width = 2880, Height = 2026, Message = "" });
            SetKeyboardField(vm, "_selectedDevice", null);
            InteractionAssert(PreviewSize() == (1980u, 2880u) && vm.SourceVideoWidth == 1980,
                "Repainting cached statistics must not restore the previous panel.");
            using (var stream = new MemoryStream())
            using (var writer = new StreamWriter(stream, leaveOpen: true))
            {
                var host = new UsbTouchBridgeHost();
                var input = (DirectUsbInputBridge)KeyboardField(host, "_bridge");
                SetKeyboardField(input, "_stdin", writer);
                SetKeyboardField(input, "<IsReady>k__BackingField", true);
                SetKeyboardField(input, "<SupportsTouchDisplayPreview>k__BackingField", true);
                SetKeyboardField(input, "<SupportsNativeKeyboardVisibility>k__BackingField", true);
                for (long generation = 1; generation <= 2; ++generation)
                {
                    SetKeyboardField(input, "_wireGeneration", generation);
                    SetKeyboardField(input, "_readyGeneration", generation);
                    KeyboardCall(vm, "PrepareReadyControlBridge", duo, host);
                    KeyboardCall(vm, "PrepareReadyControlBridge", duo, host);
                    input.SendTouchBatchAsync([new TouchPoint(1, "down", .5, .5)], 1, 1).GetAwaiter().GetResult();
                }
                var frames = MappingFrames(stream);
                InteractionAssert(frames.Count == 4 && new[] { 0, 2 }.All(i =>
                    frames[i].GetProperty("kind").GetString() == "touch_display_preview" &&
                    frames[i].GetProperty("generation").GetInt64() == i / 2 + 1 &&
                    frames[i].GetProperty("width").GetUInt32() == 1980 &&
                    frames[i + 1].GetProperty("kind").GetString() == "touch_batch"),
                    "Startup and recovery must each send the latest panel once before the first touch.");
            }
            Console.WriteLine("PASS Duo fold during startup, recovery, cached UI repaint and in-flight status polling.");
            state.SourceGeometry = (1414, 2034);
            InteractionAssert(PreviewSize() == (1980u, 2880u), "An ambiguous frame must not replace the cover.");
            state.ResetRuntimeObservations();
            state.SourceGeometry = (2880, 2880);
            InteractionAssert(PreviewSize() == (2880u, 2880u), "A new capture cannot inherit a previous Duo panel.");
            state.ResetRuntimeObservations();
            InteractionAssert(new UpdateSettings().MirroringAutoControlMode == ReverseControlMode.None,
                "Existing users must default to manual control.");
            InteractionAssert(vm.DefaultControlMethod.Mode == ReverseControlMode.Usb && !vm.AutoControlEnabled &&
                vm.ControlFallback && vm.ShowControlConfirmation && !vm.QuietControlConnection, "Unexpected connection defaults.");
            app.UpdateSettings.MirroringAutoControlMode = ReverseControlMode.Bluetooth;
            InteractionAssert(vm.AutoControlEnabled && vm.DefaultControlMethod.Mode == ReverseControlMode.Bluetooth,
                "The old automatic Bluetooth preference did not migrate.");
            foreach (var option in vm.ControlMethods)
            {
                app.IsUiPreviewMode = false;
                try { vm.DefaultControlMethod = option; }
                finally { app.IsUiPreviewMode = true; }
                InteractionAssert(store.Load().MirroringAutoControlMode == option.Mode &&
                    app.UpdateSettings.Clone().MirroringAutoControlMode == option.Mode,
                    "Control mode did not survive save/load/clone.");
            }
            app.UpdateSettings.MirroringAutoControlMode = (ReverseControlMode)999;
            InteractionAssert(!vm.AutoControlEnabled,
                "Invalid saved mode did not fall back to manual.");
            app.UpdateSettings.MirroringAutoControlMode = ReverseControlMode.None;
            Observe(streaming);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(controls.Count == 0, "Disabled auto control started a route.");

            ReverseControlMode Resolve(string id) => (ReverseControlMode)KeyboardCall(vm,
                "ResolveMirroringControlMode", ReverseControlMode.Automatic, id)!;
            var air = DeviceViewModel.FromNative(new NativeDeviceInfo { Udid = "airplay://phone", Name = "Air" });
            var network = DeviceViewModel.FromNative(new NativeDeviceInfo { Udid = "paired", Name = "Network phone", ConnectionType = "Network" });
            vm.Devices.Add(air);
            vm.Devices.Add(network);
            InteractionAssert(Resolve(state.Udid) == ReverseControlMode.Usb &&
                Resolve(air.Udid) == ReverseControlMode.Wireless && Resolve(network.Udid) == ReverseControlMode.Wireless &&
                Resolve("removed") == ReverseControlMode.None, "Match mirroring resolved the wrong source.");
            vm.Devices.Remove(air);
            vm.Devices.Remove(network);

            app.UpdateSettings.MirroringAutoControlMode = ReverseControlMode.Automatic;
            var source = vm.Devices.Single(d => d.Udid == state.Udid);
            var awaitingVideo = new NativeCaptureStatus
            {
                State = CaptureState.Streaming, Message = "VIDEO_FRAME_PENDING", AudioPackets = 14,
            };
            foreach (var cancelFromStatus in new[] { false, true })
            {
                Observe(awaitingVideo);
                InteractionAssert(vm.CanToggleMirroringControl(state.Udid, false) && !state.AutoControlAttempted,
                    "Waiting for video should allow a manual wired start without automatic startup.");
                var manual = controls[state.Udid] = new DeviceControlSession(state.Udid)
                    { WiredEnabled = true, WiredConnected = true };
                WaitReviewTask(cancelFromStatus
                    ? vm.CancelReverseControlAsync(ControlStatusMode.Usb, state.Udid)
                    : vm.ToggleWiredControlAsync(state.Udid));
                InteractionAssert(!manual.Enabled, "The manual stop left wired control enabled.");
                var firstFrame = new NativeCaptureStatus
                    { State = CaptureState.Streaming, Width = 1170, Height = 2532, VideoFrames = 1 };
                Observe(firstFrame);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
                InteractionAssert(manual.ControlStatus.Current is null && !manual.Starting && !manual.Enabled,
                    "The first frame restarted wired control after a manual stop.");
                controls.Clear();
                sessions.SetHandle(state, replacement);
                InteractionAssert(!state.AutoControlAttempted && !vm.CanToggleMirroringControl(state.Udid, false),
                    "A new session inherited the previous manual stop or video availability.");
                sessions.SetHandle(state, handle);
            }
            Console.WriteLine("PASS manual wired stop before the first frame survives decoding and resets on reconnect.");
            Observe(streaming);
            vm.Devices.Remove(source);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            InteractionAssert(!state.AutoControlAttempted && controls.Count == 0,
                "A disappearing source consumed automatic startup or started a stale route.");
            vm.Devices.Add(source);
            Observe(streaming);
            Observe(new NativeCaptureStatus { State = CaptureState.Handshaking });
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            InteractionAssert(!state.AutoControlAttempted && controls.Count == 0,
                "A transition back to handshaking consumed automatic startup.");
            Observe(streaming);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            InteractionAssert(controls.TryGetValue(state.Udid, out var resumed) &&
                resumed.ControlStatus.Current?.Mode == ControlStatusMode.Usb,
                "Automatic control did not resume after the source returned.");
            controls.Clear();

            foreach (var mode in new[] { ReverseControlMode.Usb, ReverseControlMode.Automatic, ReverseControlMode.Wireless })
            {
                state.ResetRuntimeObservations();
                app.UpdateSettings.MirroringAutoControlMode = mode;
                Observe(new NativeCaptureStatus { State = CaptureState.Handshaking });
                InteractionAssert(!state.AutoControlAttempted, "Control started before capture connected.");
                Observe(streaming);
                // Selection changes before the deferred start must not redirect it.
                SetKeyboardField(vm, "_selectedDevice", DeviceViewModel.FromNative(new NativeDeviceInfo
                { Udid = "other-selected-phone", Name = "Other", State = ConnectionState.Ready }));
                AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
                var control = controls[state.Udid];
                InteractionAssert(control.ControlStatus.QuietAutomaticStartup,
                    "Automatic USB/wireless startup did not mark its status surface as quiet.");
                InteractionAssert(control.ControlStatus.Current is { Stage: ControlStage.Failed, Prompt: null } &&
                    control.ControlStatus.Current.Mode == (mode == ReverseControlMode.Wireless ? ControlStatusMode.Wireless : ControlStatusMode.Usb) &&
                    control.WiredBridge is null && control.WirelessBridge is null && controls.Count == 1,
                    "Auto start skipped binding validation or targeted the newly selected phone.");
                var snapshot = control.ControlStatus.Current;
                Observe(streaming);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
                InteractionAssert(ReferenceEquals(snapshot, control.ControlStatus.Current),
                    "A failed automatic attempt repeated on the next poll.");
                controls.Clear();
            }

            // Stop/restart invalidates queued work and enables one fresh attempt.
            state.ResetRuntimeObservations();
            Observe(streaming);
            sessions.SetHandle(state, replacement);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(controls.Count == 0 && !state.AutoControlAttempted,
                "A stale queued start followed a replacement capture handle.");

            var pending = (HashSet<string>)KeyboardField(vm, "_mirroringControlStartup");
            pending.Add(state.Udid);
            var controlSession = new DeviceControlSession(state.Udid);
            foreach (var wireless in new[] { false, true })
            {
                var prerequisite = (Task<bool>)KeyboardCall(vm, "ConfirmReverseControlPrerequisitesAsync",
                    controlSession, wireless, CancellationToken.None)!;
                InteractionAssert(prerequisite.IsCompletedSuccessfully && prerequisite.Result &&
                    controlSession.ControlStatus.Current?.Prompt is null,
                    "Automatic startup required a second Continue confirmation.");
            }
            pending.Clear();

            var window = new ProjectionSettingsWindow(vm, () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => Task.CompletedTask, () => { }, previewOnly: true);
            window.Show();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            ((RadioButton)window.FindName("ControlSettingsTab")).IsChecked = true;
            window.UpdateLayout();
            var backgroundBox = FindVisualDescendants<CheckBox>(window).Single(box =>
                AutomationProperties.GetAutomationId(box) == "BackgroundPreviewInputCheckBox");
            InteractionAssert(!vm.BackgroundPreviewInput, "Background input must start disabled.");
            app.IsUiPreviewMode = false;
            vm.ConfirmBackgroundPreviewInput = () => false;
            backgroundBox.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            DrainDispatcher();
            InteractionAssert(!vm.BackgroundPreviewInput && backgroundBox.IsChecked == false, "Denied background input was enabled.");
            vm.ConfirmBackgroundPreviewInput = () => true;
            backgroundBox.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            DrainDispatcher();
            InteractionAssert(vm.BackgroundPreviewInput && store.Load().BackgroundPreviewInput &&
                app.UpdateSettings.Clone().BackgroundPreviewInput, "Background input did not persist.");
            backgroundBox.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            DrainDispatcher();
            InteractionAssert(!vm.BackgroundPreviewInput && !store.Load().BackgroundPreviewInput, "Background input stayed on.");
            app.IsUiPreviewMode = true;
            TestAutoControlLiveSelection(vm, app, state, sessions, controls, streaming, store, window, output);
            SaveWindowRender(window, Path.Combine(output, "mirroring-auto-control.png"));
            vm.AutoControlEnabled = false;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            SaveWindowRender(window, Path.Combine(output, "control-default.png"));
            TestUnifiedControl(vm, app, state, sessions, bindings, controls, store);
            TestInputModeSelection(vm, app, store, bindings, controls, window, output);
            window.Close();
            Console.WriteLine("PASS auto control: persisted modes, manual default, invalid mode, streaming gate, exact target, once per session, stale handle and no Continue prompt.");
            return 0;
        }
        finally
        {
            sessions.Remove(state.Udid);
            WaitReviewTask(vm.ShutdownAsync());
            app.Shutdown();
        }
    }

    private static void TestUnifiedControl(MainViewModel vm, App app, DeviceCaptureState state,
        DeviceSessionManager sessions, DeviceBindingManager bindings, Dictionary<string, DeviceControlSession> controls,
        UpdateSettingsStore store)
    {
        var settings = app.UpdateSettings.Clone();
        var originalSelection = vm.SelectedDevice;
        var source = vm.Devices.Single(d => d.Udid == state.Udid);
        var originalHandle = state.Handle!;
        var profile = bindings.CreateProfileFromIdentity("Priority", DeviceIdentityType.Wired, source.Udid, null).Profile!;
        bindings.Bind(profile.Id, DeviceIdentityType.Bluetooth, "priority-bt", "Priority", null, true);
        var attempts = new List<ReverseControlMode>();
        void CloseStatus()
        {
            foreach (var status in app.Windows.OfType<ReverseControlStatusWindow>().ToArray()) status.Close();
        }
        void Attempt(string id, ReverseControlMode mode)
        {
            InteractionAssert(id == source.Udid, "Fallback retargeted a different mirror.");
            attempts.Add(mode);
            var kind = mode switch { ReverseControlMode.Usb => ControlStatusMode.Usb,
                ReverseControlMode.Wireless => ControlStatusMode.Wireless, _ => ControlStatusMode.Bluetooth };
            var service = vm.GetControlStatus(kind, id);
            service.Begin(kind, "Priority");
            service.Failed(kind, "Priority", "fixture");
        }
        void Reset()
        {
            CloseStatus();
            attempts.Clear();
            controls.Clear();
            state.HasMirroringVideo = true;
            SetKeyboardField(vm, "_selectedDevice", source);
            vm.ControlConnector = (id, mode) => { Attempt(id, mode); return Task.CompletedTask; };
        }
        void Verify(params ReverseControlMode[] expected) =>
            InteractionAssert(attempts.SequenceEqual(expected), $"Priority mismatch: {string.Join(",", attempts)}");
        try
        {
            Reset();
            vm.AutoControlEnabled = false;
            app.IsUiPreviewMode = false;
            vm.DefaultControlMethod = vm.ControlMethods.Single(x => x.Mode == ReverseControlMode.Usb);
            vm.ControlFallback = true;
            vm.QuietControlConnection = true;
            vm.ShowControlConfirmation = false;
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb, ReverseControlMode.Wireless, ReverseControlMode.Bluetooth);
            InteractionAssert(app.Windows.OfType<ReverseControlStatusWindow>().Count(w => w.IsVisible) == 1,
                "Failed backups should leave just the final error.");
            Reset();
            vm.SwapBackupsCommand.Execute(null);
            var saved = store.Load().Clone();
            InteractionAssert(saved.ReverseBackupOrder && !saved.ShowControlConfirmation && saved.QuietControlConnection &&
                saved.MirroringAutoControlMode == ReverseControlMode.None, "Saving priorities changed the auto-start choice.");
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb, ReverseControlMode.Bluetooth, ReverseControlMode.Wireless);
            Reset();
            vm.ControlFallback = false;
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb);
            Reset();
            vm.ControlFallback = true;
            vm.DefaultControlMethod = vm.ControlMethods.Single(x => x.Mode == ReverseControlMode.Wireless);
            vm.ControlConnector = (id, mode) =>
            {
                attempts.Add(mode);
                var control = controls[id];
                control.WirelessConnected = control.WirelessEnabled = true;
                return Task.CompletedTask;
            };
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Wireless);
            InteractionAssert(vm.ControlButtonText.Contains(Localization.LocalizationService.Get("ReverseControlTransportWireless")),
                "Active transport missing from toolbar.");
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            InteractionAssert(!vm.IsDeviceControlEnabled(source.Udid) && state.Handle == originalHandle && state.HasMirroringVideo,
                "Stopping control must leave the mirror active.");
            Reset();
            vm.DefaultControlMethod = vm.ControlMethods.Single(x => x.Mode == ReverseControlMode.Usb);
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.ControlConnector = (id, mode) => { Attempt(id, mode); return pending.Task; };
            var starting = vm.ToggleControlAsync(source.Udid);
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            pending.SetResult();
            WaitReviewTask(starting);
            Verify(ReverseControlMode.Usb);
            Reset();
            vm.ControlConnector = (id, mode) =>
            {
                attempts.Add(mode);
                vm.GetControlStatus(ControlStatusMode.Usb, id).WaitForDeveloperMode("Priority", "fixture");
                return Task.CompletedTask;
            };
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb);
            Reset();
            vm.ControlConnector = (id, mode) =>
            {
                Attempt(id, mode);
                KeyboardCall(vm, "CheckControlFailure", id, new InvalidOperationException(), "apple_device_not_trusted");
                return Task.CompletedTask;
            };
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb);
            Reset();
            using var replacementHandle = new NativeSessionHandle(905, ownsHandle: false);
            vm.ControlConnector = (id, mode) =>
            {
                Attempt(id, mode);
                sessions.SetHandle(state, replacementHandle);
                return Task.CompletedTask;
            };
            WaitReviewTask(vm.ToggleControlAsync(source.Udid));
            Verify(ReverseControlMode.Usb);
            sessions.SetHandle(state, originalHandle);
            Reset();
            vm.AutoControlEnabled = true;
            var streaming = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 720, Height = 1280 };
            KeyboardCall(vm, "TryStartMirroringControl", state, streaming);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
            Verify(ReverseControlMode.Usb, ReverseControlMode.Wireless, ReverseControlMode.Bluetooth);
            KeyboardCall(vm, "TryStartMirroringControl", state, streaming);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            Verify(ReverseControlMode.Usb, ReverseControlMode.Wireless, ReverseControlMode.Bluetooth);
            Reset();
            state.AutoControlAttempted = false;
            KeyboardCall(vm, "TryStartMirroringControl", state, streaming);
            controls[state.Udid] = new DeviceControlSession(state.Udid) { WirelessEnabled = true, WirelessConnected = true };
            WaitReviewTask(vm.ToggleControlAsync(state.Udid));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
            Verify();
            TestControlContinuity(vm, app, source, state, sessions, controls, bindings, profile.Id, CloseStatus);
            Console.WriteLine("PASS preferred control, fallback order, confirmation settings, quiet failure, cancel, manual stop and stale session.");
        }
        finally
        {
            vm.ControlConnector = null;
            CloseStatus();
            controls.Clear();
            app.IsUiPreviewMode = true;
            app.RestoreUpdateSettings(settings);
            SetKeyboardField(vm, "_selectedDevice", originalSelection);
        }
    }

    private static void TestSessionNotifications(MainViewModel vm)
    {
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        var state = new DeviceCaptureState { Udid = "notification-phone" };
        using var first = new NativeSessionHandle(812, ownsHandle: false);
        using var next = new NativeSessionHandle(813, ownsHandle: false);
        sessions.Set(state);
        using var feed = vm.CaptureEvents.Subscribe();
        void Observe(CaptureState value) => KeyboardCall(vm, "ObserveCaptureSession", state,
            new NativeCaptureStatus { State = value });
        void Expect(string name) => InteractionAssert(feed.Reader.TryRead(out var observed) && observed.Name == name,
            $"Expected {name} on capture transition.");
        try
        {
            Expect("capture.snapshot");
            sessions.SetHandle(state, first);
            Observe(CaptureState.Handshaking);
            Observe(CaptureState.Error);
            InteractionAssert(!feed.Reader.TryRead(out _), "A failed startup generated capture events.");
            Observe(CaptureState.Streaming);
            Observe(CaptureState.Streaming);
            Expect("capture.started");
            sessions.SetHandle(state, next);
            Expect("capture.stopped");
            Observe(CaptureState.Streaming);
            Expect("capture.started");
            Observe(CaptureState.Error);
            sessions.SetHandle(state, null);
            Expect("capture.stopped");
            InteractionAssert(!feed.Reader.TryRead(out _), "Duplicate stop on teardown.");
        }
        finally { sessions.Remove(state.Udid); }
    }

    private static void TestInputModeSelection(MainViewModel vm, App app, UpdateSettingsStore store,
        DeviceBindingManager bindings, Dictionary<string, DeviceControlSession> controls,
        ProjectionSettingsWindow window, string output)
    {
        var picker = FindVisualDescendants<ListBox>(window).Single(list =>
            AutomationProperties.GetAutomationId(list) == "ControlInputModePicker");
        var info = FindVisualDescendants<Button>(window).Single(button =>
            AutomationProperties.GetAutomationId(button) == "ControlInputInfo");
        var reconnect = FindVisualDescendants<Button>(window).Single(button =>
            AutomationProperties.GetAutomationId(button) == "ReconnectControlButton");
        TextBlock Message(string id) => FindVisualDescendants<TextBlock>(window).Single(text =>
            AutomationProperties.GetAutomationId(text) == id);
        var hint = Message("ControlInputHint");
        var scope = Message("ControlInputScopeDescription");
        var warning = Message("ControlInputCameraWarning");
        var status = Message("ControlInputStatus");
        var error = Message("ControlInputError");
        var capabilityLabel = (TextBlock)window.FindName("SelectedControlCapabilitiesText");
        void CheckDescriptions(bool hidden, bool offline)
        {
            vm.HideInterfaceDescriptions = hidden;
            DrainDispatcher();
            window.UpdateLayout();
            foreach (var description in new[] { hint, scope, capabilityLabel })
            {
                bool visible = !hidden && (description != scope || offline);
                InteractionAssert(description.IsVisible == visible &&
                    (visible ? description.Text.Length > 0 : description.DesiredSize.Height == 0),
                    $"Unexpected description layout for {description.Name} / {description.Text}.");
            }
            InteractionAssert(info.IsEnabled && picker.IsVisible && status.IsVisible != offline &&
                warning.IsVisible == vm.ShowControlInputWarning && reconnect.IsVisible == vm.ControlInputPending,
                "The description preference must leave actions, warnings and live status intact.");
        }
        DeviceViewModel Phone(string udid, string version = "27.2.1") => DeviceViewModel.FromNative(
            new NativeDeviceInfo { Udid = udid, Name = "iPhone 17", OsVersion = version, State = ConnectionState.Ready });
        void Select(DeviceViewModel device)
        {
            SetKeyboardField(vm, "_selectedDevice", device);
            KeyboardCall(vm, "NotifyUsbControlStateChanged");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
        }
        void Choose(ControlInputMode mode)
        {
            InteractionAssert(picker.IsEnabled, "The input choice should be enabled for this device.");
            picker.SelectedItem = vm.ControlInputModes.Single(item => item.Mode == mode);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
        }
        void Inspect(int index)
        {
            var before = vm.SelectedControlInputMode;
            bool shown = false;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = app.Windows.OfType<ControlInputModeInfoWindow>().Single();
                try
                {
                    var table = (Grid)dialog.FindName("Comparison");
                    var highlighted = table.Children.OfType<Border>().Single(cell =>
                        Grid.GetRow(cell) == 0 && cell.Background != null);
                    shown = dialog.Owner == window && Grid.GetColumn(highlighted) == index + 1 &&
                        table.Children.OfType<Border>().All(cell => cell.Child is TextBlock { Text.Length: > 0 });
                    if (index == 3)
                    {
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(250));
                        SaveWindowRender(dialog, Path.Combine(output, "control-input-compare.png"));
                    }
                }
                finally { dialog.Close(); }
            }));
            info.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(shown && before == vm.SelectedControlInputMode && picker.SelectedIndex == index,
                "Opening the comparison must highlight the selected column without changing the setting.");
        }
        var air = Phone("airplay://control-mode-test");
        var wired = Phone("00008120-0123456789ABCDEF");
        var other = Phone("other-mode-test");
        var key = AppleDeviceIdentity.Key(wired.Udid);
        var profile = bindings.CreateProfileFromIdentity(wired.Name, DeviceIdentityType.Wired, wired.Udid, null).Profile!;
        bindings.Bind(profile.Id, DeviceIdentityType.AirPlay, air.Udid, air.Name, null, true);
        bindings.CreateProfileFromIdentity(other.Name, DeviceIdentityType.Wired, other.Udid, null);
        vm.Devices.Add(air);
        vm.Devices.Add(wired);
        vm.Devices.Add(other);
        app.IsUiPreviewMode = false;
        try
        {
            Select(Phone("unbound"));
            InteractionAssert(picker.Items.Count == 4 && info.IsEnabled && !picker.IsEnabled &&
                vm.SelectedControlInputMode.Mode == ControlInputMode.Auto && status.IsVisible && !hint.IsVisible,
                "An unbound mirror offered a screen authorization preference.");
            Inspect(0);
            Select(Phone(wired.Udid, "26.6"));
            InteractionAssert(!picker.IsEnabled && status.IsVisible, "Older OS versions must explain the disabled choices.");
            var frame = (Border)picker.Parent;
            void CheckPickerOutline()
            {
                InteractionAssert(frame.BorderThickness == new Thickness(1) &&
                    frame.BorderBrush is System.Windows.Media.SolidColorBrush { Color.A: > 0 } brush &&
                    brush.Color == ((System.Windows.Media.SolidColorBrush)frame.FindResource("BorderBrush")).Color &&
                    !FindVisualDescendants<Border>(picker).Any(b => b.BorderThickness != new Thickness(0)),
                    "Input modes must have one themed outer border and no extra segment outlines.");
            }
            CheckPickerOutline();
            SaveWindowRender(window, Path.Combine(output, "control-input-disabled.png"));
            Select(air);
            InteractionAssert(picker.IsEnabled && picker.SelectedIndex == 0 &&
                vm.SelectedControlInputMode.Mode == ControlInputMode.Auto,
                "The input mode menu must default to automatic selection.");
            var choices = FindVisualDescendants<ListBoxItem>(picker).ToArray();
            InteractionAssert(choices.Length == 4 && choices.All(b => b.ActualWidth > picker.ActualWidth * 0.21) &&
                info.TranslatePoint(default, window).Y < picker.TranslatePoint(default, window).Y &&
                !FindVisualDescendants<Button>(picker).Any(button => button.IsVisible) &&
                choices.Select(b => b.TranslatePoint(default, window).Y).Distinct().Count() == 1,
                "Use one help button above a single row of four segments.");
            picker.Width = 210;
            window.UpdateLayout();
            InteractionAssert(choices.Select(b => b.TranslatePoint(default, window).Y).Distinct().Count() == 2 &&
                choices.All(b => b.ActualWidth > 90), "Narrow settings must keep all four modes readable.");
            picker.ClearValue(FrameworkElement.WidthProperty);
            window.UpdateLayout();
            ApplyTheme(typeof(App).Assembly, AppTheme.Light);
            CheckDescriptions(false, offline: true);
            CheckDescriptions(true, offline: true);
            Inspect(0);
            InteractionAssert(!store.Load().ControlInputModes.ContainsKey(key), "Viewing details saved an opt-in.");
            var control = new DeviceControlSession(air.Udid) { AppleUdid = wired.Udid,
                Binding = new DeviceIdentityResolver(bindings).ResolveControlBinding(air, ReverseControlMode.Wireless) };
            controls[air.Udid] = control;
            using var fixture = new NativeKeyboardBridgeFixture(control, wireless: true);
            SetKeyboardField(fixture.Inner, "<SupportsAutomationClipboard>k__BackingField", true);
            SetKeyboardField(fixture.Inner, "_indigoKeyboard", true);
            SetKeyboardField(fixture.Inner, "<AuthMode>k__BackingField", "indigo");
            Select(air);
            CheckDescriptions(true, offline: false);
            InteractionAssert(vm.ControlInputStatus.Contains("Indigo") && !vm.ControlInputPending &&
                !vm.ToggleNativeKeyboardCommand.CanExecute(null) &&
                capabilityLabel.Text.Contains("Indigo") && !vm.CanUseDeviceClipboard(air.Udid),
                "An automatic fallback must report actual capabilities without a pending change.");
            Choose(ControlInputMode.Direct);
            CheckDescriptions(false, offline: false);
            CheckDescriptions(true, offline: false);
            Inspect(1);
            InteractionAssert(picker.SelectedIndex == 1 && vm.ControlInputPending &&
                store.Load().ControlInputModes[key] == ControlInputMode.Direct &&
                !vm.CanUseDeviceClipboard(air.Udid), "Selecting direct must not promise capabilities before reconnecting.");
            Choose(ControlInputMode.Auto);
            InteractionAssert(!vm.ControlInputPending && !store.Load().ControlInputModes.ContainsKey(key),
                "Reverting to Auto must clear the explicit preference and cancel the pending reconnect.");
            SetKeyboardField(fixture.Inner, "<AuthMode>k__BackingField", "direct");
            KeyboardCall(vm, "NotifyUsbControlStateChanged");
            Choose(ControlInputMode.MediaStream);
            CheckDescriptions(false, offline: false);
            CheckDescriptions(true, offline: false);
            Inspect(3);
            InteractionAssert(vm.ShowControlInputWarning && vm.ControlInputPending && reconnect.IsVisible &&
                reconnect.IsEnabled && vm.ControlInputStatus.Contains("Universal HID") &&
                vm.ToggleNativeKeyboardCommand.CanExecute(null) &&
                capabilityLabel.Text.Contains("Ctrl+V") && vm.CanUseDeviceClipboard(air.Udid) &&
                control.InputMode == ControlInputMode.Auto && fixture.Host.IsReady &&
                store.Load().ControlInputModes[key.ToLowerInvariant()] == ControlInputMode.MediaStream &&
                app.UpdateSettings.Clone().ControlInputModes[key] == ControlInputMode.MediaStream,
                "Opt-in did not save, omitted the warning or interrupted a live route.");
            SaveWindowRender(window, Path.Combine(output, "control-input-pending.png"));
            SetKeyboardField(fixture.Host, "<AllowsScreenStream>k__BackingField", true);
            Select(air);
            InteractionAssert(!reconnect.IsVisible && !vm.ReconnectControlCommand.CanExecute(null),
                "Control settings offered to tear down CoreDevice mirroring.");
            SetKeyboardField(fixture.Host, "<AllowsScreenStream>k__BackingField", false);
            Select(other);
            InteractionAssert(picker.SelectedIndex == 0 && !reconnect.IsVisible, "Same-named device inherited media auth.");
            Choose(ControlInputMode.Indigo);
            CheckDescriptions(false, offline: true);
            CheckDescriptions(true, offline: true);
            Inspect(2);
            Select(wired);
            InteractionAssert(picker.SelectedIndex == 3, "USB did not share the bound AirPlay phone's preference.");
            var blocked = Path.Combine(Path.GetFullPath(output), "blocked-input-mode");
            File.WriteAllText(blocked, "not a directory");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(
                blocked, "settings.json")));
            Choose(ControlInputMode.Auto);
            InteractionAssert(picker.SelectedIndex == 3 && vm.ControlInputError.Length > 0 && error.IsVisible,
                "Failed save did not restore the visible preference.");
            SetKeyboardField(app, "_settingsStore", store);
            Choose(ControlInputMode.Auto);
            Select(air);
            InteractionAssert(picker.SelectedIndex == 0 && !reconnect.IsVisible && vm.ControlInputError.Length == 0 &&
                !store.Load().ControlInputModes.ContainsKey(key) &&
                store.Load().ControlInputModes[other.Udid] == ControlInputMode.Indigo,
                "Reverting one preference changed another phone or left a pending restart.");
            CheckPickerOutline();
            SaveWindowRender(window, Path.Combine(output, "control-input-default.png"));
            ApplyTheme(typeof(App).Assembly, AppTheme.Dark);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
            CheckDescriptions(true, offline: false);
            CheckPickerOutline();
            SaveWindowRender(window, Path.Combine(output, "control-input-dark.png"));
            CheckDescriptions(false, offline: false);
            SaveWindowRender(window, Path.Combine(output, "control-input-descriptions.png"));
            CheckDescriptions(true, offline: false);
            // Stop before any process can contact a phone. A mode-only
            // reconnect must retain the transport and skip duplicate prompts.
            Choose(ControlInputMode.MediaStream);
            app.UpdateSettings.ControlPrerequisiteShows.Clear();
            var gate = (SemaphoreSlim)KeyboardField(vm, "_lockdownHandshakeGate");
            InteractionAssert(gate.Wait(0), "Control handshake gate already held by another operation.");
            try
            {
                var restart = (Task)KeyboardCall(vm, "ReconnectControlAsync")!;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                InteractionAssert(control.ControlStatus.Current is { Mode: ControlStatusMode.Wireless, Prompt: null } &&
                    control.InputMode == ControlInputMode.MediaStream && control.WirelessBridge is not null &&
                    control.Starting && !vm.ReconnectControlCommand.CanExecute(null),
                    "Applying the preference did not restart the bound wireless route with the requested mode.");
                Choose(ControlInputMode.Auto);
                InteractionAssert(control.InputMode == ControlInputMode.MediaStream,
                    "Changing a preference mid-start replaced the admitted mode.");
                WaitReviewTask(vm.CancelReverseControlAsync(ControlStatusMode.Wireless, air.Udid));
                WaitReviewTask(restart);
            }
            finally { gate.Release(); }
            InteractionAssert(!control.Enabled && !control.Starting && !control.Stopping,
                "Cancelling a mode switch left a half-open control session.");
            var invalid = Path.Combine(Path.GetFullPath(output), "invalid-input-mode.json");
            File.WriteAllText(invalid, """
                {"ControlInputModes":{"valid":"Indigo","old":2,"invalid":"not-supported"}}
                """);
            var repaired = new UpdateSettingsStore(invalid).Load();
            InteractionAssert(repaired.ControlInputModes.Count == 1 &&
                repaired.ControlInputModes["VALID"] == ControlInputMode.Indigo,
                "Damaged preferences must not enable screen streams or lose a valid sibling.");
            Console.WriteLine("PASS control input mode: defaults, USB/AirPlay identity, per-device save/clone/rollback, active fallback, pending reconnect and projection ownership.");
        }
        finally
        {
            app.IsUiPreviewMode = true;
            SetKeyboardField(app, "_settingsStore", store);
            controls.Clear();
        }
    }

    private static void TestAutoControlLiveSelection(MainViewModel vm, App app, DeviceCaptureState state,
        DeviceSessionManager sessions, Dictionary<string, DeviceControlSession> controls,
        NativeCaptureStatus streaming, UpdateSettingsStore store, ProjectionSettingsWindow window, string output)
    {
        ((RadioButton)window.FindName("ControlSettingsTab")).IsChecked = true;
        window.UpdateLayout();
        var combo = FindVisualDescendants<ComboBox>(window).Single(box =>
            System.Windows.Automation.AutomationProperties.GetAutomationId(box) == "DefaultControlMethodComboBox");
        var option = vm.ControlMethods.Single(item => item.Mode == ReverseControlMode.Usb);
        void Observe()
        {
            KeyboardCall(vm, "ObserveMirroringVideo", state, streaming);
            KeyboardCall(vm, "TryStartMirroringControl", state, streaming);
        }
        vm.AutoControlEnabled = false;
        combo.SelectedItem = vm.ControlMethods.Single(x => x.Mode == ReverseControlMode.Wireless);
        AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
        state.ResetRuntimeObservations();
        Observe();
        InteractionAssert(!state.AutoControlAttempted, "Off must not consume the stream's automatic startup attempt.");
        var blocked = Path.Combine(output, "blocked-auto-settings");
        File.WriteAllText(blocked, "blocked");
        SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(Path.GetFullPath(blocked), "settings.json")));
        app.IsUiPreviewMode = false;
        try
        {
            combo.SelectedItem = option;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            InteractionAssert(vm.DefaultControlMethod.Mode == ReverseControlMode.Wireless &&
                ReferenceEquals(combo.SelectedItem, vm.DefaultControlMethod) &&
                vm.MirroringAutoControlStatus.Length > 0 && !controls.ContainsKey(state.Udid),
                "A failed dropdown save must restore the visible choice, show its error and avoid starting control.");
            SetKeyboardField(app, "_settingsStore", store);
            combo.SelectedItem = option;
            InteractionAssert(!vm.AutoControlEnabled && !controls.ContainsKey(state.Udid), "Choosing a default enabled automatic control.");
            vm.AutoControlEnabled = true;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            InteractionAssert(store.Load().MirroringAutoControlMode == ReverseControlMode.Usb &&
                ReferenceEquals(combo.SelectedItem, option) && vm.MirroringAutoControlStatus.Length == 0 &&
                controls.TryGetValue(state.Udid, out var control) && control.ControlStatus.Current?.Mode == ControlStatusMode.Usb,
                "Choosing USB while mirroring is already streaming did not save and attempt the exact device.");
            var snapshot = controls[state.Udid].ControlStatus.Current;
            Observe();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            InteractionAssert(ReferenceEquals(snapshot, controls[state.Udid].ControlStatus.Current),
                "A failed automatic attempt restarted without a new preference selection.");
            controls.Clear();
            // Rapid choices must cancel old queued work, even if the final mode matches it again.
            combo.SelectedItem = vm.ControlMethods.Single(item => item.Mode == ReverseControlMode.Wireless);
            combo.SelectedItem = option;
            vm.AutoControlEnabled = false;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            InteractionAssert(controls.Count == 0, "A stale selected mode started after the user turned automatic control off.");

            var pending = (HashSet<string>)KeyboardField(vm, "_mirroringControlStartup");
            pending.Add(state.Udid);
            vm.AutoControlEnabled = true;
            combo.SelectedItem = option;
            Observe();
            InteractionAssert(!state.AutoControlAttempted, "A temporarily busy device consumed its only automatic attempt.");
            pending.Clear();
            Observe();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            InteractionAssert(controls.ContainsKey(state.Udid), "Automatic startup did not resume after the temporary guard cleared.");
            controls.Clear();
            state.AutoControlAttempted = false;
            var manual = new DeviceControlSession(state.Udid) { WiredEnabled = true };
            var manualStatus = manual.ControlStatus.Current;
            controls[state.Udid] = manual;
            Observe();
            manual.WiredEnabled = false;
            Observe();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            InteractionAssert(ReferenceEquals(manualStatus, manual.ControlStatus.Current),
                "Manually stopping an existing control route must not automatically restart it.");
            controls.Clear();
        }
        finally { app.IsUiPreviewMode = true; SetKeyboardField(app, "_settingsStore", store); }
        Console.WriteLine("PASS auto-control dropdown: live selection, disk roundtrip, visible save rollback/error, retry, stale choices, busy guard and once-per-choice startup.");
    }
}
