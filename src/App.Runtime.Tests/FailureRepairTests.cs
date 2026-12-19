using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunFailureRepairTests()
    {
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        try
        {
            TestRepairRotation();
            TestRepairOutputValidation();
            TestRepairPreferences(app);
            TestRepairPreferencesWithBindings(app);
            TestRepairCompactGuidance(app);
            TestAirPlayProfileGuidance(app);
            TestSharedAirPlayStop(app);
            TestRepairStallWarning();
            TestUsbOrientationRetryNotice();
            TestUsbOrientationNoticeSwitchesSource(app);
            TestUsbProjectionSettingsReportsTeardownFailure(app);
            TestRepairTimelineAndFrames();
            TestRepairSetupLayout(app);
            TestRepairWindowLimits();
            TestRepairPanelGestures();
            TestReverseControlCursorShapes();
            TestParallelMediaOutputUi();
            Console.WriteLine("Failure repair regressions passed: rotation, dimensions, persisted selection, timeline, media frames, cursor and parallel outputs.");
            return 0;
        }
        finally { app.Shutdown(); }
    }

    private static void TestUsbOrientationRetryNotice()
    {
        using var fixture = new CaptureReviewFixture();
        var state = new DeviceCaptureState { Udid = "repair-wired-orientation" };
        var status = (Interop.NativeCaptureStatus)fixture.Status("Streaming");
        IEnumerable<CaptureStatusNoticeWindow> Notices() => Application.Current.Windows
            .OfType<CaptureStatusNoticeWindow>().Where(notice => notice.IsVisible);
        void Publish(string message)
        {
            status.Message = message;
            KeyboardCall(fixture.Vm, "UpdateUsbOrientationWarning", state, status);
        }

        try
        {
            Publish("USB_ORIENTATION_UNAVAILABLE");
            InteractionAssert(!Notices().Any(), "The startup direction warning opened a retry notice.");
            Publish("USB_ORIENTATION_RETRIES_EXHAUSTED");
            var first = Notices().Single();
            Publish("USB_ORIENTATION_RETRIES_EXHAUSTED");
            InteractionAssert(Notices().Single() == first && first.IsWarning && !state.HasUsbOrientationWarning,
                "The same orientation outage produced a duplicate notice or kept the banner behind the dialog.");
            first.Close();
            Publish("USB_ORIENTATION_RETRIES_EXHAUSTED");
            InteractionAssert(!Notices().Any(), "The dismissed notice reopened before orientation recovered.");
            Publish("投屏中");
            Publish("USB_ORIENTATION_RETRIES_EXHAUSTED");
            InteractionAssert(Notices().Single() != first, "Recovery did not rearm the direction warning.");
            Publish("投屏中");
            InteractionAssert(!Notices().Any() && !state.HasUsbOrientationWarning,
                "Recovery left a stale direction warning visible.");

            var clicks = 0;
            var switchNotice = CaptureStatusNoticeWindow.CreateUsbOrientationWarning("iPhone", () => ++clicks == 2);
            switchNotice.Show();
            try
            {
                var switchButton = (Button)switchNotice.FindName("RecoveryButton");
                InteractionAssert(switchButton.IsVisible && switchNotice.HasRecoveryAction,
                    "The orientation notice must show its mode switch action.");
                switchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                InteractionAssert(switchNotice.IsVisible && clicks == 1,
                    "A rejected mode switch should leave the notice available for retry.");
                switchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                InteractionAssert(!switchNotice.IsVisible && clicks == 2,
                    "The mode switch action did not close its notice after succeeding.");
            }
            finally { if (switchNotice.IsVisible) switchNotice.Close(); }
        }
        finally { Publish("投屏中"); }
    }

    private static int RunUsbOrientationWarningPreview()
    {
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnLastWindowClose };
        app.InitializeComponent();
        Localization.LocalizationService.Initialize(Localization.LocalizationService.SimplifiedChinese);
        CaptureStatusNoticeWindow.CreateUsbOrientationWarning("iPhone", () => true).Show();
        return app.Run();
    }

    private static int RunUsbOrientationSwitchLive(bool fromSettings = false)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        if (fromSettings) SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        DiagnosticLogger.Initialize();
        var window = new MainWindow { ShowInTaskbar = false, Width = 1800, Height = 820 };
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        var failure = string.Empty;
        var notices = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        notices.Tick += (_, _) =>
        {
            foreach (var notice in app.Windows.OfType<CaptureStatusNoticeWindow>()
                         .Where(notice => notice.IsVisible && notice.HasFailure).ToArray())
            {
                failure = $"{notice.BodyText} ({notice.FailureCodeText})";
                notice.Close();
            }
        };
        void WaitUntil(Func<bool> condition, TimeSpan timeout, string description)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.Elapsed < timeout && failure.Length == 0 && !condition())
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            InteractionAssert(failure.Length == 0 && condition(), $"{description} {failure}");
        }
        notices.Start();
        try
        {
            window.Show();
            bool Wired(DeviceViewModel device) => !device.IsWireless && !device.IsPairedNetwork && !device.IsMediaCast;
            WaitUntil(() => vm.Devices.Any(Wired), TimeSpan.FromSeconds(45), "No wired test device was discovered.");
            var device = vm.Devices.Single(Wired);
            vm.SelectedDevice = device;
            vm.SelectedUsbProjectionMode = vm.UsbProjectionModes.Single(option => option.Mode == UsbProjectionMode.AirPlay);
            vm.SelectedMirroringAutoControlMode = vm.MirroringAutoControlModes[0];
            InteractionAssert(vm.StartCommand.CanExecute(null), "The wired test device cannot start mirroring.");
            vm.StartCommand.Execute(null);
            WaitUntil(() => vm.HasMirroringVideo, TimeSpan.FromSeconds(65), "AirPlay did not display a real frame.");
            var firstHandle = vm.CurrentSessionHandle;
            Console.WriteLine($"LIVE AirPlay frame: {vm.SourceVideoWidth}x{vm.SourceVideoHeight}, session {firstHandle}.");

            var previews = (MultiDevicePreviewManager)KeyboardField(window, "_secondaryMirrors");
            var opened = previews.ShowAsync(device);
            WaitReviewTask(opened);
            InteractionAssert(opened.Result.Success, $"The independent preview could not open. {opened.Result.Message}");
            var previewWindows = (System.Collections.IDictionary)KeyboardField(previews, "_windows");
            var preview = (NativePreviewWindow)previewWindows[device.Udid]!;
            var transitions = new List<ulong>();
            vm.DeviceSessionHandleChanged += (udid, handle) =>
            {
                if (DeviceViewModel.UdidEquals(device.Udid, udid)) transitions.Add(handle);
            };

            var state = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateDeviceState", device)!;
            var core = (Interop.NativeCore)KeyboardField(vm, "_core");
            void VerifySwitch(UsbProjectionMode mode, Action selectMode)
            {
                var oldHandle = vm.CurrentSessionHandle;
                transitions.Clear();
                selectMode();
                WaitUntil(() => !vm.IsBusy && vm.HasMirroringVideo && vm.CurrentSessionHandle != oldHandle,
                    TimeSpan.FromSeconds(115), $"Switching to {mode} did not restart mirroring with a real frame.");
                var resumed = core.GetDeviceSessionStatus(state.Handle!);
                InteractionAssert(state.UsbProjectionMode == mode &&
                    transitions.Count >= 2 && transitions[0] == 0 && transitions[^1] == vm.CurrentSessionHandle &&
                    resumed.VideoFrames > 0 && resumed.Width > 0 && resumed.Height > 0,
                    $"The old session was not released before {mode} delivered video.");
                InteractionAssert(ReferenceEquals(previewWindows[device.Udid], preview) &&
                    preview.SessionHandle == vm.CurrentSessionHandle,
                    "The independent preview did not follow the replacement session.");
                Console.WriteLine($"LIVE {mode} frame: {resumed.Width}x{resumed.Height}, session {vm.CurrentSessionHandle}, frames {resumed.VideoFrames}.");
            }

            if (fromSettings)
            {
                KeyboardCall(window, "OnCloseDevicePanelClick", window, new RoutedEventArgs());
                KeyboardCall(window, "SetSettingsPanelVisible", true);
                ((RadioButton)window.FindName("ProjectionSettingsTab")).IsChecked = true;
                FinishWorkspaceReveal(window);
                var selector = (ListBox)window.FindName("UsbProjectionModeList");
                selector.BringIntoView();
                window.UpdateLayout();
                WaitUntil(() => selector.IsVisible && selector.IsEnabled,
                    TimeSpan.FromSeconds(4),
                    $"Live selector unavailable. Visible={selector.IsVisible}, enabled={selector.IsEnabled}, " +
                    $"settings={vm.UsbProjectionSettingsVisibility}, canChange={vm.CanChangeUsbProjectionMode}, " +
                    $"panel={((FrameworkElement)window.FindName("ControlPanel")).Visibility}, " +
                    $"page={((FrameworkElement)window.FindName("ProjectionSettingsScrollViewer")).Visibility}.");
                foreach (var mode in new[] { UsbProjectionMode.Demo, UsbProjectionMode.AirPlay })
                {
                    VerifySwitch(mode, () =>
                    {
                        selector.SetCurrentValue(ListBox.SelectedItemProperty,
                            vm.UsbProjectionModes.Single(option => option.Mode == mode));
                        InteractionAssert(vm.IsBusy && selector.IsVisible && !selector.IsEnabled,
                            "The mode selector disappeared or accepted another switch while restarting.");
                    });
                    InteractionAssert(selector.IsVisible && selector.IsEnabled &&
                        selector.SelectedItem is UsbProjectionModeOption option && option.Mode == mode,
                        "The mode selector did not recover after the new frame arrived.");
                }
            }
            else
            {
                VerifySwitch(UsbProjectionMode.Demo, () =>
                {
                    var status = core.GetDeviceSessionStatus(state.Handle!);
                    status.Message = "USB_ORIENTATION_RETRIES_EXHAUSTED";
                    KeyboardCall(vm, "UpdateUsbOrientationWarning", state, status);
                    var warning = app.Windows.OfType<CaptureStatusNoticeWindow>().Single(notice => notice.IsVisible);
                    ((Button)warning.FindName("RecoveryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
            }
            return 0;
        }
        finally
        {
            notices.Stop();
            CloseWorkspaceTestWindow(window, TimeSpan.FromSeconds(90));
            app.Shutdown();
        }
    }

    private static void TestUsbProjectionSettingsReportsTeardownFailure(App app)
    {
        using var fixture = new CaptureReviewFixture();
        var vm = (MainViewModel)fixture.Vm;
        var source = (DeviceViewModel)fixture.Device("usb-settings-teardown-failure");
        var (rawState, _) = fixture.State(source.Udid, 198);
        var state = (DeviceCaptureState)rawState;
        var preferences = app.UpdateSettings.Clone();
        var coreGate = (SemaphoreSlim)KeyboardField(vm, "_coreGate");
        vm.Devices.Add(source);
        SetKeyboardField(vm, "_selectedDevice", source);
        fixture.OnStop = _ => throw new InvalidOperationException("Simulated teardown failure");
        CaptureStatusNoticeWindow? observed = null;
        var watcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        watcher.Tick += (_, _) =>
        {
            if (observed is not null) return;
            observed = app.Windows.OfType<CaptureStatusNoticeWindow>().FirstOrDefault(notice => notice.IsVisible);
            observed?.Close();
        };
        watcher.Start();
        try
        {
            var selector = new ListBox { DataContext = vm };
            selector.SetBinding(UIElement.IsEnabledProperty, nameof(MainViewModel.CanChangeUsbProjectionMode));
            InteractionAssert((bool)KeyboardCall(vm, "TryBeginSessionLifecycleOperation", source.Udid)! &&
                !selector.IsEnabled, "Starting a capture lifecycle operation did not disable the selector.");
            KeyboardCall(vm, "EndSessionLifecycleOperation", source.Udid);
            InteractionAssert(vm.UsbProjectionSettingsVisibility == Visibility.Visible && selector.IsEnabled,
                "Active wired projection hid or disabled the mode selector.");
            vm.SelectedUsbProjectionMode = vm.UsbProjectionModes.Single(option => option.Mode == UsbProjectionMode.Demo);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (observed is null && watch.Elapsed < TimeSpan.FromSeconds(5))
                AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            InteractionAssert(observed is { HasFailure: true } &&
                observed.TitleText == Localization.LocalizationService.Format("UsbProjectionModeSwitchFailedFormat", source.DisplayName) &&
                observed.FailureStageText == CaptureErrorGuidance.FailureStageText(Interop.CaptureFailureStage.SessionTeardown) &&
                fixture.Stops == 1 && fixture.Destroys == 1 && !state.HasSession &&
                !vm.IsBusy && vm.CanChangeUsbProjectionMode && coreGate.CurrentCount == 1 &&
                vm.CaptureStatus == observed.BodyText,
                "Failed teardown did not report the switch error and release the capture controls.");
        }
        finally
        {
            watcher.Stop();
            app.RestoreUpdateSettings(preferences);
        }
    }

    private static void TestUsbOrientationNoticeSwitchesSource(App app)
    {
        using var fixture = new CaptureReviewFixture();
        var vm = (MainViewModel)fixture.Vm;
        var source = (DeviceViewModel)fixture.Device("orientation-warning-source");
        var selected = (DeviceViewModel)fixture.Device("orientation-warning-selected");
        var (rawState, _) = fixture.State(source.Udid, 197);
        var state = (DeviceCaptureState)rawState;
        var preferences = app.UpdateSettings.Clone();
        var coreGate = (SemaphoreSlim)KeyboardField(vm, "_coreGate");
        vm.Devices.Add(source);
        vm.Devices.Add(selected);
        SetKeyboardField(vm, "_selectedDevice", selected);
        var status = (Interop.NativeCaptureStatus)fixture.Status("Streaming");
        status.Message = "USB_ORIENTATION_RETRIES_EXHAUSTED";
        coreGate.Wait();
        try
        {
            KeyboardCall(vm, "UpdateUsbOrientationWarning", state, status);
            var notice = app.Windows.OfType<CaptureStatusNoticeWindow>().Single(window => window.IsVisible);
            var button = (Button)notice.FindName("RecoveryButton");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(!notice.IsVisible && vm.IsBusy && vm.SelectedDevice == selected &&
                state.UsbProjectionMode == UsbProjectionMode.Demo &&
                app.UpdateSettings.DeviceVideoPreferences[source.Udid].UsbProjectionMode == UsbProjectionMode.Demo &&
                !app.UpdateSettings.DeviceVideoPreferences.ContainsKey(selected.Udid),
                "One click must save Demo mode and start a restart for the affected source only.");
        }
        finally
        {
            // Allow the switch to reach the session gate without opening real USB hardware.
            SetKeyboardField(vm, "_disposed", true);
            coreGate.Release();
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            KeyboardCall(vm, "ClearUsbOrientationNotice", source.Udid);
            app.RestoreUpdateSettings(preferences);
        }
    }

    private static void TestRepairRotation()
    {
        var expected = new[] { (0.2, 0.3), (0.3, 0.8), (0.8, 0.7), (0.7, 0.2) };
        for (var turn = 0; turn < 4; ++turn)
        {
            var point = BluetoothMouseOrientationMapper.MapNormalized(.2, .3, 1280, 720, turn,
                BluetoothMouseDirection.Up, BluetoothMouseDirection.Up, false, false);
            InteractionAssert(Math.Abs(point.X - expected[turn].Item1) < 1e-9 &&
                Math.Abs(point.Y - expected[turn].Item2) < 1e-9,
                $"Rotation {turn} disagrees with the renderer's UV transform.");
            foreach (var direction in Enum.GetValues<BluetoothMouseDirection>())
            foreach (var reverseX in new[] { false, true })
            foreach (var reverseY in new[] { false, true })
            {
                var mapped = BluetoothMouseOrientationMapper.MapNormalized(.2, .3, 1280, 720,
                    turn, direction, direction, reverseX, reverseY);
                var restored = BluetoothMouseOrientationMapper.UnmapNormalized(mapped.X, mapped.Y,
                    1280, 720, turn, direction, direction, reverseX, reverseY);
                InteractionAssert(Math.Abs(restored.X - .2) < 1e-9 && Math.Abs(restored.Y - .3) < 1e-9,
                    "Rotation/calibration inverse failed.");
            }
        }
        var delta = BluetoothMouseOrientationMapper.Map(3, 4, 1280, 720, 1,
            BluetoothMouseDirection.Up, BluetoothMouseDirection.Up, false, false);
        InteractionAssert(delta == (4d, -3d), "Relative input must use the renderer's inverse rotation.");
    }

    private static void TestRepairStallWarning()
    {
        var window = new MainWindow { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
            typeof(MainWindow).GetMethod("OnLoaded", KeyboardTestMembers, null,
                [typeof(object), typeof(RoutedEventArgs)], null)!);
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        using var fixture = new CaptureReviewFixture();
        try
        {
            window.Show();
            SetKeyboardField(vm, "_selectedDevice", fixture.Device("airplay://repair-stall"));
            var status = (Interop.NativeCaptureStatus)fixture.Status("Streaming");
            status.Message = "AirPlay video stalled";
            KeyboardCall(vm, "ApplyCaptureStatus", status);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            var warning = (TextBlock)window.FindName("CaptureWarningText");
            Console.WriteLine($"Stall warning: VM={vm.CaptureWarningVisibility}, UI={warning.Visibility}, text={warning.Text}, status={vm.CaptureStatus}");
            InteractionAssert(vm.CaptureWarningVisibility == Visibility.Visible &&
                warning.Visibility == Visibility.Visible && warning.Text == vm.CaptureStatus &&
                warning.Text == Localization.LocalizationService.Get("WirelessVideoStalled"),
                "Wireless stall message was hidden behind the native preview.");
            status.Message = "AirPlay video streaming";
            KeyboardCall(vm, "ApplyCaptureStatus", status);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(warning.Visibility == Visibility.Collapsed,
                "Recovered video retained the old stall warning.");

            SetKeyboardField(vm, "_selectedDevice", fixture.Device("repair-wired-orientation"));
            var orientationWarning = (TextBlock)window.FindName("UsbOrientationWarningText");
            status.Message = "USB_ORIENTATION_UNAVAILABLE";
            KeyboardCall(vm, "ApplyCaptureStatus", status);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(vm.IsCapturing && orientationWarning.IsVisible &&
                orientationWarning.Text == Localization.LocalizationService.Get("UsbOrientationWarning"),
                "Missing USB rotation metadata did not leave capture active with an inline warning.");
            var independentWarning = PreviewStatusOverlayWindow.ShowFor(new WindowInteropHelper(window).Handle);
            try
            {
                InteractionAssert(independentWarning.IsVisible && !independentWarning.ShowActivated &&
                    !independentWarning.IsHitTestVisible &&
                    independentWarning.Content is Border { Child: TextBlock text } &&
                    text.Text == orientationWarning.Text,
                    "The independent preview's orientation warning must show the same text without taking input.");
            }
            finally { independentWarning.Close(); }
            status.Message = "投屏中";
            KeyboardCall(vm, "ApplyCaptureStatus", status);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
            InteractionAssert(vm.IsCapturing && !orientationWarning.IsVisible,
                "Restored rotation metadata did not clear the inline warning.");
        }
        finally { CloseWorkspaceTestWindow(window); WaitReviewTask(vm.ShutdownAsync()); }
    }

    private static void TestRepairCompactGuidance(App app)
    {
        var describe = typeof(MainWindow).GetMethod("CompactLaunchErrorMessage",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        InteractionAssert((string)describe.Invoke(null, [new TimeoutException("opaque timeout"), "device_discovery"])! ==
            Localization.LocalizationService.Get("CompactLaunchDeviceUnavailable") &&
            (string)describe.Invoke(null, [new TimeoutException("preview reason"), "preview_start"])! == "preview reason",
            "Shortcut discovery timeout did not explain the missing device, or hid a preview failure.");
        var window = new MainWindow { ShowInTaskbar = false, ShowActivated = false };
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        using var fixture = new CaptureReviewFixture();
        var device = (DeviceViewModel)fixture.Device("repair-compact-unbound");
        var gate = (SemaphoreSlim)KeyboardField(window, "_compactLaunchGate");
        var options = typeof(App).GetProperty("LaunchOptions", KeyboardTestMembers)!;
        var previous = options.GetValue(app);
        var prompts = 0;
        var rescue = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(50) };
        rescue.Tick += (_, _) =>
        {
            foreach (var prompt in app.Windows.OfType<AppPromptWindow>().ToArray())
            { ++prompts; prompt.Close(); }
        };
        rescue.Start();
        try
        {
            options.SetValue(app, new CompactLaunchOptions(true, device.Udid));
            KeyboardCall(window, "ShowDeviceProfileGuidance", device);
            options.SetValue(app, new CompactLaunchOptions(false, null));
            gate.Wait();
            try { KeyboardCall(window, "ShowDeviceProfileGuidance", device); }
            finally { gate.Release(); }
            InteractionAssert(prompts == 0 &&
                !((HashSet<string>)KeyboardField(window, "_deviceProfileGuidanceShown")).Contains(device.Udid),
                "Cold or forwarded shortcut discovery opened onboarding and blocked startup.");
        }
        finally
        {
            rescue.Stop();
            options.SetValue(app, previous);
            CloseWorkspaceTestWindow(window);
            WaitReviewTask(vm.ShutdownAsync());
        }
    }

    private static void TestAirPlayProfileGuidance(App app)
    {
        var main = CreateWorkspaceTestWindow(app);
        var vm = (MainViewModel)main.DataContext;
        using var fixture = new CaptureReviewFixture();
        var first = (DeviceViewModel)fixture.Device("airplay://profile-first");
        var second = (DeviceViewModel)fixture.Device("airplay://profile-second");
        AppPromptWindow[] Prompts() => main.OwnedWindows.OfType<AppPromptWindow>().ToArray();
        // Fail cleanly if an older build starts a nested modal loop on discovery.
        var rescue = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        var blocked = false;
        rescue.Tick += (_, _) =>
        {
            if (main.IsEnabled) return;
            blocked = true;
            foreach (var prompt in app.Windows.OfType<AppPromptWindow>().ToArray()) prompt.Close();
        };
        rescue.Start();
        try
        {
            vm.Devices.Add(first);
            vm.Devices.Add(second);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(220));
            InteractionAssert(!blocked && main.IsEnabled && vm.Devices.Contains(first) && vm.Devices.Contains(second) &&
                Prompts() is [{ IsVisible: true, ShowActivated: false }],
                "A binding invitation blocked AirPlay discovery or appeared for each sender.");
            var prompt = Prompts().Single();
            KeyboardCall(prompt, "OnCancelClick", prompt, new RoutedEventArgs());
            InteractionAssert(Prompts().Length == 0 && !main.OwnedWindows.OfType<DeviceBindingWindow>().Any(),
                "Dismissing AirPlay guidance opened the binding window.");
            vm.Devices.Add((DeviceViewModel)fixture.Device("airplay://profile-third"));
            var next = Prompts().Single();
            KeyboardCall(next, "OnConfirmClick", next, new RoutedEventArgs());
            InteractionAssert(Prompts().Length == 0 && main.OwnedWindows.OfType<DeviceBindingWindow>().Any(w => w.IsVisible),
                "Accepting AirPlay guidance must still open device binding.");
            Console.WriteLine("PASS AirPlay sources arrive together without blocking, one invitation, cancel and accept.");
        }
        finally
        {
            rescue.Stop();
            CloseWorkspaceTestWindow(main);
            WaitReviewTask(vm.ShutdownAsync());
        }
    }

    private static void TestSharedAirPlayStop(App app)
    {
        var main = CreateWorkspaceTestWindow(app);
        var vm = (MainViewModel)main.DataContext;
        var core = (Interop.NativeCore)KeyboardField(vm, "_core");
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        using var fixture = new CaptureReviewFixture();
        var a = (DeviceViewModel)fixture.Device("airplay://stop-a");
        var b = (DeviceViewModel)fixture.Device("airplay://stop-b");
        using var first = core.CreateExternalSession("stop-fixture-a", false, 0).Handle!;
        using var second = core.CreateExternalSession("stop-fixture-b", false, 0).Handle!;
        var target = new DeviceCaptureState { Udid = a.Udid, Handle = first };
        var peer = new DeviceCaptureState { Udid = b.Udid, Handle = second };
        var answer = false;
        var prompts = 0;
        var correctDefault = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            var prompt = app.Windows.OfType<AppPromptWindow>().FirstOrDefault(w => w.IsVisible);
            if (prompt is null) return;
            ++prompts;
            correctDefault &= prompt.CancelIsDefault && prompt.PromptBody.Contains("2");
            KeyboardCall(prompt, answer ? "OnConfirmClick" : "OnCancelClick", prompt, new RoutedEventArgs());
        };
        bool Confirm() => (bool)KeyboardCall(vm, "ConfirmAirPlayReceiverStop", target, first)!;
        timer.Start();
        try
        {
            sessions.Set(target);
            SetKeyboardField(vm, "_selectedDevice", a);
            InteractionAssert(Confirm() && prompts == 0, "A single AirPlay sender must still stop directly.");
            sessions.Set(peer);
            var cancel = (Task)KeyboardCall(vm, "StopAsync")!;
            WaitReviewTask(cancel);
            InteractionAssert(prompts == 1 && correctDefault && target.HasSession && peer.HasSession &&
                !target.IsStopping && !peer.IsStopping, "Cancel on shared AirPlay stop disrupted a session.");
            answer = true;
            InteractionAssert(Confirm() && prompts == 2, "Explicit confirmation could not stop a shared receiver.");
            Console.WriteLine("PASS shared AirPlay stop warns before teardown, defaults to cancel and preserves both sessions.");
        }
        finally
        {
            timer.Stop();
            SetKeyboardField(vm, "_selectedDevice", null);
            sessions.Remove(a.Udid);
            sessions.Remove(b.Udid);
            CloseWorkspaceTestWindow(main);
            WaitReviewTask(vm.ShutdownAsync());
        }
    }

    private static void TestRepairOutputValidation()
    {
        using var fixture = new CaptureReviewFixture();
        var window = new MediaOutputSettingsWindow((MainViewModel)fixture.Vm, previewOnly: true);
        try
        {
            foreach (var (width, height, valid) in new[] {
                (160, 160, true), (3840, 2160, true), (159, 160, false),
                (161, 160, false), (3842, 2160, false), (160, 2162, false) })
            {
                foreach (var (follow, interpolate) in new[] { (false, false), (true, false), (false, true) })
                {
                    var accepted = window.TryReadOutputSettings(new TextBox { Text = width.ToString() },
                        new TextBox { Text = height.ToString() }, new TextBox { Text = follow || interpolate ? "" : "30" },
                        new TextBox { Text = "6000" }, out _, out _, out var fps, out _, follow, interpolate);
                    InteractionAssert(accepted == valid && (!accepted || fps == (interpolate ? 90 : follow ? 0 : 30)),
                        $"Output size {width}x{height} validation failed (follow={follow}, interpolate={interpolate}).");
                }
            }
            var auth = MediaOutputService.DescribeOutputError("[whip] HTTP error 401 Unauthorized");
            var refused = MediaOutputService.DescribeOutputError("Connection to tcp://test failed: Connection refused");
            var pipe = MediaOutputService.DescribeOutputError("Broken pipe");
            InteractionAssert(auth.Priority > pipe.Priority && refused.Priority > pipe.Priority &&
                auth.Message.Contains("401"), "Network errors must outrank secondary pipe failures.");
            InteractionAssert(MediaOutputService.DescribeOutputError("Error number -138 occurred").Message ==
                    Localization.LocalizationService.Get("StreamingConnectionTimeout") &&
                MediaOutputService.DescribeOutputError("Error number -107 occurred").Message ==
                    Localization.LocalizationService.Get("StreamingConnectionRefused"),
                "Windows FFmpeg numeric network errors were not recognized.");
        }
        finally { window.Close(); }
    }

    private static void TestRepairPreferences(App app)
    {
        using var fixture = new CaptureReviewFixture();
        var vm = (MainViewModel)fixture.Vm;
        const string id = "failure-repair-preferences";
        var preferences = app.UpdateSettings.DeviceVideoPreferences;
        preferences[id] = new DeviceVideoPreferences(1280, 720, 30, DecoderPreference.SoftwareCompatible);
        try
        {
            var observed = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(MainViewModel.SelectedDevice)) return;
                observed = true;
                InteractionAssert(vm.SelectedFrameRate == 30 && vm.SelectedResolutionPreset.Width == 1280,
                    "Selection observers saw stale defaults before saved settings were restored.");
            };
            KeyboardCall(vm, "SetSelectedDevice", fixture.Device(id), false);
            var state = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateDeviceState", vm.SelectedDevice!)!;
            InteractionAssert(observed && state.RenderWidth == 1280 && state.RenderHeight == 720 &&
                state.FrameRate == 30 && state.DecoderPreference == DecoderPreference.SoftwareCompatible,
                "Restored session lost persisted device video settings.");
        }
        finally { preferences.Remove(id); }
    }

    private static void TestRepairTimelineAndFrames()
    {
        var window = new MainWindow { ShowInTaskbar = false };
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        try
        {
            SetKeyboardField(window, "_mediaProgramDuration", 1000d);
            foreach (var rate in new[] { .5, 1d, 2d })
            {
                SetKeyboardField(window, "_mediaTimelineAnchorPosition", 10d);
                SetKeyboardField(window, "_mediaTimelineRunning", true);
                SetKeyboardField(window, "_mediaPlaybackSpeed", rate);
                SetKeyboardField(window, "_mediaTimelineAnchorUtc", DateTime.UtcNow.AddSeconds(-4));
                var actual = (double)KeyboardCall(window, "ReadMediaCastTimelinePosition")!;
                InteractionAssert(Math.Abs(actual - (10 + rate * 4)) < .2, "Media timeline ignored speed.");
            }
            SetKeyboardField(window, "_mediaCastActive", true);
            var ctor = typeof(DeviceViewModel).GetConstructors(KeyboardTestMembers).Single();
            SetKeyboardField(vm, "_selectedDevice", ctor.Invoke([DeviceViewModel.MediaCastUdid,
                "media", "", "", "", "", Enum.Parse(ctor.GetParameters()[6].ParameterType, "Ready")]));
            var host = (Grid)window.FindName("MediaCastVideoHost");
            host.Background = Brushes.Red;
            host.Measure(new Size(640, 360));
            host.Arrange(new Rect(0, 0, 640, 360));
            var frame = (Interop.Nv12VideoFrame?)KeyboardCall(window, "CaptureMediaCastNv12Frame", 640u, 360u);
            InteractionAssert(frame is { Width: 640, Height: 360 } && frame.Pixels.Length == 640 * 360 * 3 / 2,
                "Media cast frame provider did not return an owned NV12 frame.");
            InteractionAssert(frame!.Pixels[0] == 54 && frame.Pixels[640 * 360] == 99 &&
                frame.Pixels[640 * 360 + 1] == 255,
                "Media cast rendering lost the known red source pixels.");
            // The production reader runs on a worker. Exercise its dispatcher
            // handoff as well as the direct UI-thread rendering path.
            var read = Task.Run(() => (Interop.Nv12VideoFrame?)KeyboardCall(window,
                "CaptureMediaCastNv12Frame", 640u, 360u));
            WaitReviewTask(read);
            InteractionAssert(read.Result is not null && read.Result.Pixels.SequenceEqual(frame.Pixels),
                "Worker frame capture failed or returned a blank payload.");
        }
        finally
        {
            SetKeyboardField(window, "_mediaCastActive", false);
            CloseWorkspaceTestWindow(window);
            WaitReviewTask(vm.ShutdownAsync());
        }
    }

    private static void TestRepairPreferencesWithBindings(App app)
    {
        const string target = "repair-bound-device";
        app.UpdateSettings.DeviceVideoPreferences[target] = new(1280, 720, 30, DecoderPreference.SoftwareCompatible);
        var window = new MainWindow { ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
            typeof(MainWindow).GetMethod("OnLoaded", KeyboardTestMembers, null,
                [typeof(object), typeof(RoutedEventArgs)], null)!);
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        using var deviceFixture = new CaptureReviewFixture();
        var device = (DeviceViewModel)deviceFixture.Device(target);
        try
        {
            window.Show();
            ((HashSet<string>)KeyboardField(window, "_deviceProfileGuidanceShown")).Add(target);
            vm.Devices.Add(device);
            KeyboardCall(vm, "SetSelectedDevice", device, false);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            var resolution = (ComboBox)window.FindName("ResolutionComboBox");
            var fps = (ComboBox)window.FindName("FrameRateComboBox");
            Console.WriteLine($"Bound preferences: selected={vm.SelectedDevice?.Udid}; VM={vm.SelectedResolutionPreset.Width}x{vm.SelectedResolutionPreset.Height}/{vm.SelectedFrameRate}; resolution={resolution.SelectedItem}; fps={fps.SelectedItem}; saved={app.UpdateSettings.DeviceVideoPreferences[target]}");
            InteractionAssert(ReferenceEquals(resolution.SelectedItem, vm.SelectedResolutionPreset) &&
                (int)fps.SelectedItem == 30 && vm.SelectedResolutionPreset.Width == 1280,
                "Real main-window bindings replaced restored device settings with defaults.");
            var settings = KeyboardCall(vm, "CaptureSessionStartSettings",
                KeyboardCall(vm, "GetOrCreateDeviceState", device)!)!;
            InteractionAssert(ReadProperty<uint>(settings, "RenderWidth") == 1280 &&
                ReadProperty<uint>(settings, "RenderHeight") == 720 && ReadProperty<int>(settings, "FrameRate") == 30,
                "The native start request did not retain saved dimensions and FPS.");
        }
        finally
        {
            app.UpdateSettings.DeviceVideoPreferences.Remove(target);
            CloseWorkspaceTestWindow(window);
            WaitReviewTask(vm.ShutdownAsync());
        }
    }

    private static void TestRepairSetupLayout(App app)
    {
        SetAuditCulture("ja-JP");
        IPhoneMirror.UI.Services.AccessibilityAppearance.Apply(app, 2.25, false);
        using var fixture = new CaptureReviewFixture();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "repair-setup-" + Guid.NewGuid().ToString("N"), "state.json");
        var window = new FirstRunSetupWindow((MainViewModel)fixture.Vm,
            new FirstRunSetupStore(path), previewOnly: true)
            { Width = 600, Height = 540, ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            window.Width = 600; window.Height = 540;
            window.UpdateLayout();
            var skip = (Button)window.FindName("Skip");
            var next = (Button)window.FindName("Next");
            var a = skip.TransformToAncestor(window).TransformBounds(new Rect(skip.RenderSize));
            var b = next.TransformToAncestor(window).TransformBounds(new Rect(next.RenderSize));
            InteractionAssert(a.Right <= b.Left && b.Right <= 600 && b.Width >= 112,
                "Japanese skip text pushed the next button out of the minimum-size wizard.");
        }
        finally
        {
            SetKeyboardField(window, "_allowClose", true);
            window.Close();
            IPhoneMirror.UI.Services.AccessibilityAppearance.Apply(app, 1, false);
            SetAuditCulture("en-US");
        }
    }

    private static void TestRepairWindowLimits()
    {
        var window = new MainWindow { ShowInTaskbar = false, MinWidth = 4000, MinHeight = 3000 };
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            var controller = typeof(App).Assembly.GetType("IPhoneMirror.SharedUI.Services.WindowWorkAreaController", true)!;
            controller.GetMethod("Attach", KeyboardTestMembers | System.Reflection.BindingFlags.Static)!.Invoke(null, [window]);
            var memory = Marshal.AllocHGlobal(40);
            try
            {
                Marshal.Copy(new byte[40], 0, memory, 40);
                RepairSendMessage(handle, 0x0024, 0, memory);
                var maxWidth = Marshal.ReadInt32(memory, 8);
                var maxHeight = Marshal.ReadInt32(memory, 12);
                var minWidth = Marshal.ReadInt32(memory, 24);
                var minHeight = Marshal.ReadInt32(memory, 28);
                InteractionAssert(maxWidth > 0 && maxHeight > 0 && minWidth <= maxWidth && minHeight <= maxHeight,
                    "Main window minimum tracking size exceeds its monitor's maximize work area.");
                window.MinWidth = window.MinHeight = 0;
                window.MaxWidth = 500;
                window.MaxHeight = 400;
                Marshal.Copy(new byte[40], 0, memory, 40);
                RepairSendMessage(handle, 0x0024, 0, memory);
                var scale = RepairGetDpiForWindow(handle) / 96d;
                InteractionAssert(Marshal.ReadInt32(memory, 8) <= Math.Ceiling(500 * scale) &&
                    Marshal.ReadInt32(memory, 12) <= Math.Ceiling(400 * scale) &&
                    Marshal.ReadInt32(memory, 32) <= Math.Ceiling(500 * scale) &&
                    Marshal.ReadInt32(memory, 36) <= Math.Ceiling(400 * scale),
                    "Work-area constraints overrode an explicit maximum window size.");
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
        finally { CloseWorkspaceTestWindow(window); WaitReviewTask(vm.ShutdownAsync()); }
    }

    private static void TestRepairPanelGestures()
    {
        var method = typeof(MainWindow).GetMethod("SendNavigationGestureAsync",
            KeyboardTestMembers | System.Reflection.BindingFlags.Static)!;
        foreach (var cancel in new[] { false, true })
        foreach (var bottom in new[] { false, true })
        {
            var current = true;
            var points = new List<(string State, double X, double Y)>();
            var route = new MappedTouchRoute("fixture", () => current, (state, x, y, _) =>
            {
                points.Add((state, x, y));
                if (cancel && state == "move") current = false;
                return Task.CompletedTask;
            }, (x, y) => (x, y));
            var sent = (Task<bool>)method.Invoke(null, [route, BluetoothShortcutAction.ControlCenter, bottom, false])!;
            WaitReviewTask(sent);
            InteractionAssert(sent.Result == !cancel, "Interrupted panel gestures must not report success.");
            InteractionAssert(points[0].State == "down" && points[^1].State == "up" &&
                points.Count == (cancel ? 3 : 14), "Panel gesture did not release its captured contact.");
            InteractionAssert(bottom ? points[^1].Y < points[0].Y : points[^1].Y > points[0].Y,
                "Panel gesture used the wrong screen edge.");
        }
        foreach (var action in new[] { BluetoothShortcutAction.Home, BluetoothShortcutAction.AppSwitcher })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var lastMove = -1L;
            var release = -1L;
            var route = new MappedTouchRoute("fixture", () => true, (state, x, y, _) =>
            {
                if (state == "move") lastMove = clock.ElapsedMilliseconds;
                if (state == "up") release = clock.ElapsedMilliseconds;
                return Task.CompletedTask;
            }, (x, y) => (x, y));
            WaitReviewTask((Task)method.Invoke(null, [route, action, false, true])!);
            InteractionAssert(lastMove >= 0 && release >= lastMove &&
                (action == BluetoothShortcutAction.Home ? release - lastMove < 100 : release - lastMove >= 350),
                "Duo Home must lift immediately and App Switcher must pause before lifting.");
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint RepairSendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint RepairGetDpiForWindow(nint hwnd);
}
