using System.IO;
using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestParallelMediaOutputUi(string? output = null)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(
            new System.Windows.Threading.DispatcherSynchronizationContext());
        try { TestParallelMediaOutputUiCore(output); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void TestRecordingPreferences(MainViewModel vm, ParallelOutputSession recording, string output)
    {
        var app = (App)Application.Current;
        var original = app.UpdateSettings.Clone();
        var source = vm.SelectedDevice!.Udid;
        var originalStore = KeyboardField(app, "_settingsStore");
        var preview = app.IsUiPreviewMode;
        var path = Path.Combine(output, "recording-settings.json");
        var store = new Updater.UpdateSettingsStore(path);
        var window = new MediaOutputSettingsWindow(vm);
        TextBox Field(string name) => (TextBox)window.FindName("Record" + name + "Box");
        void Click(string name) => ((Button)window.FindName(name + "RecordingPreferencesButton"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            SetKeyboardField(app, "_settingsStore", store);
            app.IsUiPreviewMode = false;
            var other = new Updater.RecordingPreferences(640, 480, 25, 3000, false, 80);
            app.UpdateSettings.RecordingByDevice["other-device"] = other;
            app.UpdateSettings.RecordingByDevice["invalid-device"] = other with { Width = 161 };
            Field("Width").Text = "1280";
            Field("Height").Text = "720";
            Field("Fps").Text = "48";
            Field("Bitrate").Text = "9500";
            Field("Offset").Text = "-120";
            var follow = (CheckBox)window.FindName("RecordFollowPreviewBox");
            follow.IsChecked = true;
            Click("Save");
            Field("Width").Text = "161";
            Click("Save");
            Field("Width").Text = "640";
            Field("Offset").Text = "1001";
            Click("Save");
            SetKeyboardField(app, "_settingsStore", new Updater.UpdateSettingsStore(Path.Combine(path, "blocked.json")));
            Field("Offset").Text = "0";
            Click("Save");
            InteractionAssert(app.UpdateSettings.RecordingFor(source)?.Width == 1280,
                "Failed writes must not replace the last saved settings in memory.");
            SetKeyboardField(app, "_settingsStore", store);
            app.RestoreUpdateSettings(store.Load());
            InteractionAssert(app.UpdateSettings.RecordingFor(source.ToUpperInvariant()) ==
                new Updater.RecordingPreferences(1280, 720, 48, 9500, true, -120) &&
                app.UpdateSettings.RecordingFor("other-device") == other &&
                app.UpdateSettings.RecordingFor("invalid-device") is null,
                "Invalid edits must not overwrite this device's saved settings or affect other devices.");
            var reopened = new MediaOutputSettingsWindow(vm, previewOnly: true) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                reopened.Show();
                reopened.UpdateLayout();
                InteractionAssert(((TextBox)reopened.FindName("RecordWidthBox")).Text == "1280" &&
                    ((TextBox)reopened.FindName("RecordHeightBox")).Text == "720" &&
                    ((TextBox)reopened.FindName("RecordFpsBox")).Text == "48" &&
                    ((TextBox)reopened.FindName("RecordBitrateBox")).Text == "9500" &&
                    ((TextBox)reopened.FindName("RecordOffsetBox")).Text == "-120" &&
                    ((CheckBox)reopened.FindName("RecordFollowPreviewBox")).IsChecked == true,
                    "Reopening must restore the saved recording values including the hidden fixed rate.");
            }
            finally { reopened.Close(); }
            follow.IsChecked = false;
            Field("Width").Text = "1280";
            Field("Offset").Text = "-120";
            Click("Save");
            var start = vm.StartShortcutRecordingAsync(source);
            WaitReviewTask(start);
            InteractionAssert(start.Result.Success && recording.LastRequest is { Width: 1280, Height: 720,
                FrameRate: 48, BitrateKbps: 9500, FollowPreview: false, DeviceAudioOffsetMs: -120, MicrophoneDevice: null },
                "The shortcut must apply the device's saved settings without enabling a microphone.");
            WaitReviewTask(vm.StopRecordingAsync(source));
            Click("Reset");
            var reset = store.Load();
            InteractionAssert(reset.RecordingFor(source) is null && reset.RecordingFor("other-device") == other &&
                Field("Fps").Text == "30" &&
                Field("Bitrate").Text == "6000" && Field("Offset").Text == "0" && follow.IsChecked == false,
                "Reset must clear the saved settings and restore defaults.");
        }
        finally
        {
            app.IsUiPreviewMode = preview;
            SetKeyboardField(app, "_settingsStore", originalStore);
            window.Close();
            app.RestoreUpdateSettings(original);
        }
    }

    private static void TestParallelMediaOutputUiCore(string? output)
    {
        TestStopDrainsRecordingBeforePreviewDetach();
        using var fixture = new CaptureReviewFixture();
        var vm = (MainViewModel)fixture.Vm;
        fixture.State("parallel-output-test", 811);
        var primary = (Models.DeviceViewModel)fixture.Device("parallel-output-test");
        vm.Devices.Add(primary);
        SetKeyboardField(vm, "_selectedDevice", primary);
        var byDevice = (Dictionary<string, MediaOutputCoordinator>)KeyboardField(vm, "_deviceOutputs");
        var pendingPaths = (Dictionary<string, string>)KeyboardField(vm, "_pendingRecordings");
        var secondRecording = new ParallelOutputSession();
        var secondStream = new ParallelOutputSession();
        var secondOutputs = new MediaOutputCoordinator(secondRecording, secondStream);
        byDevice["parallel-shortcut-other"] = secondOutputs;
        var recording = new ParallelOutputSession();
        var streaming = new ParallelOutputSession();
        var outputs = new MediaOutputCoordinator(recording, streaming);
        byDevice["parallel-output-test"] = outputs;
        SetKeyboardField(vm, "_mediaOutputCapabilitiesLoaded", true);
        SetKeyboardField(vm, "_mediaOutputCapabilities", new MediaOutputCapabilities(
            true, true, true, true, true, true, true, "libx264", "unused", ""));
        outputs.StatusChanged += (status, failed) => KeyboardCall(vm, "OnDeviceOutputStatusChanged", "parallel-output-test", status, failed);
        secondOutputs.StatusChanged += (status, failed) => KeyboardCall(vm, "OnDeviceOutputStatusChanged", "parallel-shortcut-other", status, failed);
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            TestRecordingPreferences(vm, recording, output);
            pendingPaths.Clear();
        }
        var window = new MediaOutputSettingsWindow(vm) { ShowInTaskbar = false, ShowActivated = false };
        PlaceOnReviewScreen(window, "Mirract QA - Output");
        // Load the real controls, but don't probe external components or
        // enumerate hardware: this fixture supplies output capabilities.
        window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
            window.GetType().GetMethod("OnLoaded", KeyboardTestMembers |
                System.Reflection.BindingFlags.DeclaredOnly)!);
        Task<(bool Success, string Message)> Start(MediaOutputKind kind, string? microphone = null) =>
            (Task<(bool Success, string Message)>)KeyboardCall(vm, "StartMediaOutputAsync",
                new MediaOutputRequest(kind, kind == MediaOutputKind.Recording
                    ? Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4") : "unused", 160, 160, 20, 500,
                    MicrophoneDevice: microphone))!;
        void Capture(string name)
        {
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80)); window.UpdateLayout();
            if (output is not null) SaveWindowRender(window, Path.Combine(output, name + ".png"));
        }
        try
        {
            const string otherDevice = "parallel-shortcut-other";
            var (shortcutState, shortcutHandle) = fixture.State(otherDevice, 812);
            vm.Devices.Add((Models.DeviceViewModel)fixture.Device(otherDevice));
            var shortcutStatus = fixture.Status("Streaming");
            SetKeyboardField(shortcutStatus, "Width", 1080u);
            SetKeyboardField(shortcutStatus, "Height", 2400u);
            fixture.SetReader(handle => ReferenceEquals(handle, shortcutHandle) ? shortcutStatus :
                throw new InvalidOperationException("Wrong recording status source."));
            var shortcutRecording = vm.StartShortcutRecordingAsync(otherDevice);
            WaitReviewTask(shortcutRecording);
            InteractionAssert(shortcutRecording.Result.Success && secondRecording.SessionHandle == 812 &&
                vm.IsRecordingSource(otherDevice) && vm.SelectedDevice?.Udid == "parallel-output-test" &&
                secondRecording.LastRequest is { Width: 972, Height: 2160, FrameRate: 30, BitrateKbps: 6000 },
                "The recording shortcut must target its preview without changing the primary selection.");
            WaitReviewTask(vm.StopRecordingAsync(otherDevice));
            pendingPaths.Clear();
            var missing = vm.StartRecordingAsync(160, 160, 30, 6000, "closed-preview");
            WaitReviewTask(missing);
            InteractionAssert(!missing.Result.Success && !secondRecording.IsRunning && !recording.IsRunning,
                "An unavailable shortcut target must never start recording the selected phone.");
            var gate = (SemaphoreSlim)KeyboardField(vm, "_mediaOutputGate");
            gate.Wait();
            Task<(bool Success, string Message)> stale;
            try
            {
                stale = vm.StartRecordingAsync(160, 160, 30, 6000, otherDevice);
                fixture.Property(shortcutState, "Handle", fixture.Handle(813));
            }
            finally { gate.Release(); }
            WaitReviewTask(stale);
            InteractionAssert(!stale.Result.Success && !secondRecording.IsRunning && !recording.IsRunning,
                "A queued recording must not follow the original device onto a replacement session.");
            window.Show();
            window.UpdateLayout();
            KeyboardCall(window, "ApplyPreviewOutputDefaults", true);
            KeyboardCall(window, "RestoreRecordingPreferences");
            KeyboardCall(window, "UpdateStartButtons");
            Capture("record-preferences");
            var tabs = Visuals(window).OfType<TabControl>().First();
            var recordButton = (Button)window.FindName("StartRecordingButton");
            var streamButton = (Button)window.FindName("StartStreamingButton");
            var follow = (CheckBox)window.FindName("RecordFollowPreviewBox");
            var recordingRate = (TextBox)window.FindName("RecordFpsBox");
            InteractionAssert(follow.IsChecked == false && recordingRate.Visibility == Visibility.Visible,
                "Raw fixed-rate recording remains the default.");
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(recordingRate.Visibility == Visibility.Hidden,
                "The fixed-rate setting must not imply CFR when following preview.");
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            var cameraButton = (Button)window.FindName("StartVirtualCameraButton");
            var recordMicrophone = (ComboBox)window.FindName("RecordMicrophoneBox");
            InteractionAssert(recordMicrophone.SelectedValue is "", "The recording microphone must default to off.");
            const string microphoneId = "@device:recording-microphone";
            KeyboardCall(window, "SetMicrophones", (object)new[] { new MicrophoneDevice("Test microphone", microphoneId) });
            recordMicrophone.SelectedValue = microphoneId;
            foreach (var name in new[] { "RecordWidthBox", "RecordHeightBox", "StreamWidthBox", "StreamHeightBox" })
                ((TextBox)window.FindName(name)).Text = "160";
            // The loaded handler is intentionally disabled in this fixture.
            ((TextBox)window.FindName("RecordFpsBox")).Text = "20";
            var interpolate = (CheckBox)window.FindName("StreamInterpolateBox");
            var manualRate = (TextBox)window.FindName("StreamFpsBox");
            var interpolatedRate = (TextBox)window.FindName("InterpolatedStreamFpsBox");
            var description = (TextBlock)window.FindName("StreamInterpolationDescription");
            var recordOffset = (TextBox)window.FindName("RecordOffsetBox");
            var streamOffset = (TextBox)window.FindName("StreamOffsetBox");
            InteractionAssert(recordOffset.Text == "0" && streamOffset.Text == "0",
                "A new source must not shift either audio track.");
            window.Resources["InterfaceDescriptionsVisibility"] = Visibility.Visible;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(description.Visibility == Visibility.Visible, "The streaming explanation must be visible when enabled.");
            window.Resources["InterfaceDescriptionsVisibility"] = Visibility.Collapsed;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(description.Visibility == Visibility.Collapsed && interpolate.Visibility == Visibility.Visible,
                "Hiding interface descriptions must hide only the explanation, not the opt-in checkbox.");
            foreach (var section in new[] { "Record", "Stream" })
                InteractionAssert(((TextBlock)window.FindName(section + "OffsetDescription")).Visibility == Visibility.Collapsed &&
                    ((TextBox)window.FindName(section + "OffsetBox")).Visibility == Visibility.Visible,
                    "The offset must remain editable with its description hidden.");
            InteractionAssert(((TextBlock)window.FindName("RecordingPreferencesDescription")).Visibility == Visibility.Collapsed &&
                ((Button)window.FindName("SaveRecordingPreferencesButton")).Visibility == Visibility.Visible,
                "Hiding recording preferences help must leave Save visible.");
            window.Resources.Remove("InterfaceDescriptionsVisibility");
            recordOffset.Text = "200";
            streamOffset.Text = "−150";
            if (output is not null)
            {
                tabs.SelectedIndex = 0;
                window.UpdateLayout();
                recordOffset.BringIntoView();
                Capture("record-audio-offset");
                tabs.SelectedIndex = 1;
                window.UpdateLayout();
                streamOffset.BringIntoView();
                Capture("stream-audio-offset");
                tabs.SelectedIndex = 0;
            }
            InteractionAssert(interpolate.IsChecked == false &&
                manualRate is { IsReadOnly: false, Text: "30", Visibility: Visibility.Visible } &&
                interpolatedRate.Visibility == Visibility.Collapsed, "Original streaming defaults to an editable 30 fps.");
            manualRate.Text = "47";
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(interpolatedRate is { IsReadOnly: true, Text: "90", Visibility: Visibility.Visible } &&
                manualRate is { Text: "47", Visibility: Visibility.Collapsed }, "Opt-in must show 90 fps without overwriting the draft.");
            tabs.SelectedIndex = 1;
            Capture("stream-90-opt-in");
            tabs.SelectedIndex = 0;
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(manualRate is { IsReadOnly: false, Text: "47", Visibility: Visibility.Visible } &&
                interpolatedRate.Visibility == Visibility.Collapsed, "Opting out must restore the user's chosen original rate.");
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            foreach (var name in new[] { "RecordBitrateBox", "StreamBitrateBox" }) ((TextBox)window.FindName(name)).Text = "500";
            ((TextBox)window.FindName("StreamDestinationBox")).Text = "rtmp://127.0.0.1/live/test";
            KeyboardCall(window, "UpdateStartButtons");
            Capture("record-idle");
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Capture("record-follow-preview");
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            var deviceBox = (ComboBox)window.FindName("OutputDeviceBox");
            var addressBox = (TextBox)window.FindName("StreamDestinationBox");
            var streamingMicrophone = (ComboBox)window.FindName("MicrophoneBox");
            var capabilities = (MediaOutputCapabilities)KeyboardField(vm, "_mediaOutputCapabilities");
            WaitReviewTask(secondOutputs.StartAsync(812,
                new(MediaOutputKind.Rtmp, "unused", 160, 160, 20, 500, MicrophoneDevice: "other-live"), capabilities));
            WaitReviewTask(secondOutputs.StartAsync(812,
                new(MediaOutputKind.Recording, "unused", 160, 160, 20, 500, MicrophoneDevice: "other-record"), capabilities));
            follow.IsChecked = true;
            deviceBox.SelectedIndex = 1;
            InteractionAssert(follow.IsChecked == false && recordingRate.Text == "30" &&
                !((Button)window.FindName("SaveRecordingPreferencesButton")).IsEnabled,
                "A second device must not inherit preview mode or allow saving during a recording.");
            InteractionAssert(recordOffset.Text == "0" && streamOffset.Text == "0",
                "Audio offset drafts leaked to a second device.");
            InteractionAssert(interpolate.IsChecked == false && !interpolate.IsEnabled && manualRate is { Text: "20", IsReadOnly: true },
                "An already-live device must display its own locked 20 FPS mode, not another device's draft.");
            InteractionAssert(Equals(streamingMicrophone.SelectedValue, "other-live") &&
                Equals(recordMicrophone.SelectedValue, "other-record"),
                "Switching devices must show both active microphones even when neither was enumerated.");
            WaitReviewTask(secondOutputs.StopAsync(MediaOutputKind.Recording));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(recordMicrophone.Items.Count == 2 && recordMicrophone.SelectedValue is "" &&
                Equals(streamingMicrophone.SelectedValue, "other-live"),
                "A live-only microphone leaked into the idle recording picker.");
            WaitReviewTask(secondOutputs.StopAsync());
            InteractionAssert(vm.SelectedDevice?.Udid == otherDevice && addressBox.Text.Length == 0,
                "Selecting a second device must show a separate streaming destination.");
            addressBox.Text = "srt://127.0.0.1:9000";
            deviceBox.SelectedIndex = 0;
            InteractionAssert(Equals(recordMicrophone.SelectedValue, microphoneId) && streamingMicrophone.SelectedValue is "" &&
                streamingMicrophone.Items.Count == 2, "Active microphones leaked into the other device's draft or inventory.");
            InteractionAssert(vm.SelectedDevice?.Udid == primary.Udid && addressBox.Text == "rtmp://127.0.0.1/live/test",
                "Switching back must restore the first device's settings.");
            InteractionAssert(follow.IsChecked == true && recordingRate.Text == "20",
                "Switching back must restore both the preview selection and the hidden recording rate.");
            follow.IsChecked = false;
            InteractionAssert(recordOffset.Text == "200" && streamOffset.Text == "−150",
                "Switching devices lost separate recording and streaming offsets.");
            InteractionAssert(interpolate.IsChecked == true && manualRate.Text == "47",
                "Returning to a device must restore both the opt-in and the original FPS draft.");
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            if (int.TryParse(Environment.GetEnvironmentVariable("MIRRACT_REVIEW_OUTPUT_SECONDS"), out var seconds) &&
                seconds is > 0 and <= 60)
            {
                AdvanceDispatcher(TimeSpan.FromSeconds(seconds));
                InteractionAssert(vm.SelectedDevice?.Udid == otherDevice && deviceBox.SelectedItem == vm.SelectedDevice,
                    "Selecting the second device through the actual dropdown must change the output target.");
                Console.WriteLine("PASS actual dropdown selection changed the output device.");
                Capture("output-after-ui-selection");
                deviceBox.SelectedItem = primary;
            }
            var start = Start(MediaOutputKind.Rtmp, microphoneId);
            WaitReviewTask(start);
            InteractionAssert(start.Result.Success && vm.CanStartRecording && !vm.CanStartStreaming,
                "A live stream must leave the recording slot available.");
            KeyboardCall(window, "UpdateStartButtons");
            InteractionAssert(((Button)window.FindName("StartRecordingButton")).IsEnabled,
                "The recording button remained disabled while streaming.");
            InteractionAssert(streamButton.IsEnabled && Equals(streamButton.Content, window.FindResource("StopStreamingOnly")),
                "The live stream action must change to its enabled stop action.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            window.UpdateLayout();
            var recordBounds = recordButton.TransformToAncestor(window).TransformBounds(new Rect(recordButton.RenderSize));
            InteractionAssert(Equals(recordMicrophone.SelectedValue, microphoneId),
                "Switching devices lost the recording microphone selection.");
            recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(160));
            InteractionAssert(recording.LastRequest?.MicrophoneDevice == microphoneId &&
                streaming.LastRequest?.MicrophoneDevice == microphoneId &&
                vm.IsRecordingMediaOutput &&
                vm.CanStopRecording && vm.CanStopStreaming && !vm.CanStartRecording && !vm.CanStartStreaming,
                "The recording did not route the selected microphone independently of the live stream.");
            var readOnlyWindow = new MediaOutputSettingsWindow(vm, previewOnly: true)
                { ShowInTaskbar = false, ShowActivated = false };
            try
            {
                readOnlyWindow.Show();
                readOnlyWindow.UpdateLayout();
                InteractionAssert(!((Button)readOnlyWindow.FindName("StopAllOutputsButton")).IsEnabled,
                    "Read-only preview exposed a live stop-all command.");
                KeyboardCall(readOnlyWindow, "OnStopAllClick", readOnlyWindow, new RoutedEventArgs());
                InteractionAssert(vm.IsRecordingMediaOutput && vm.IsStreamingMediaOutput,
                    "Read-only preview stopped active outputs.");
            }
            finally { readOnlyWindow.Close(); }
            KeyboardCall(vm, "OnMediaOutputStatusChanged", "HTTP 401 fixture", true);
            InteractionAssert(((TextBlock)window.FindName("FeedbackText")).Text == vm.MediaOutputStatus,
                "Failure feedback retained a stale success message.");
            KeyboardCall(vm, "OnMediaOutputStatusChanged", "Stopped", false);
            InteractionAssert(vm.MediaOutputStatus == Localization.LocalizationService.Get("MediaOutputRecordingAndStreaming"),
                "A stale stopped event hid the active parallel outputs.");
            InteractionAssert(!vm.CanUseVirtualCamera, "Virtual camera must remain exclusive.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            window.UpdateLayout();
            var stopBounds = recordButton.TransformToAncestor(window).TransformBounds(new Rect(recordButton.RenderSize));
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
            // An asynchronously settling WPF transform can differ by a fraction of a DIP.
            // Verify that all four edges stay on the same physical pixels.
            static bool SamePixel(double a, double b, double scale) => Math.Round(a * scale) == Math.Round(b * scale);
            Console.WriteLine($"Recording toggle: enabled={recordButton.IsEnabled}; content={recordButton.Content}; before={recordBounds}; after={stopBounds}");
            InteractionAssert(recordButton.IsEnabled && Equals(recordButton.Content, window.FindResource("StopRecordingOnly")) &&
                SamePixel(recordBounds.Left, stopBounds.Left, dpi.DpiScaleX) && SamePixel(recordBounds.Right, stopBounds.Right, dpi.DpiScaleX) &&
                SamePixel(recordBounds.Top, stopBounds.Top, dpi.DpiScaleY) && SamePixel(recordBounds.Bottom, stopBounds.Bottom, dpi.DpiScaleY),
                "Recording must switch to stop on the same button without moving it.");
            Capture("record-running");
            // A stop action must bypass any invalid edits to future start settings.
            ((TextBox)window.FindName("RecordWidthBox")).Text = "invalid";
            recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(vm.IsMediaOutputRunning && !vm.IsRecordingMediaOutput &&
                vm.CanStopStreaming && !vm.CanStopRecording && vm.CanStartRecording,
                "Stopping recording stopped or hid the remaining stream.");
            InteractionAssert(Equals(recordButton.Content, window.FindResource("StartRecording")), "Recording button did not reset after stop.");
            ((TextBox)window.FindName("RecordWidthBox")).Text = "160";
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            recordOffset.Text = "1001";
            recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            InteractionAssert(!vm.IsRecordingMediaOutput, "An invalid audio offset started the encoder.");
            recordOffset.Text = "200";
            recordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(vm.IsRecordingMediaOutput && recording.LastRequest is { FollowPreview: true, DeviceAudioOffsetMs: 200 } &&
                streaming.LastRequest?.FollowPreview == false,
                "The opt-in recording setting did not reach its own output request.");
            follow.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            tabs.SelectedIndex = 1; window.UpdateLayout();
            var streamBounds = streamButton.TransformToAncestor(window).TransformBounds(new Rect(streamButton.RenderSize));
            Capture("stream-running");
            ((TextBox)window.FindName("StreamWidthBox")).Text = "invalid";
            streamButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(!vm.IsStreamingMediaOutput && vm.IsRecordingMediaOutput &&
                Equals(streamButton.Content, window.FindResource("StartStreaming")), "Stopping the stream through its own button affected recording.");
            InteractionAssert(streamingMicrophone.SelectedValue is "" && Equals(recordMicrophone.SelectedValue, microphoneId),
                "The external stream's microphone replaced the idle draft after stop.");
            ((TextBox)window.FindName("StreamWidthBox")).Text = "160";
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            streamButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            window.UpdateLayout();
            InteractionAssert(vm.IsStreamingMediaOutput && Equals(streamButton.Content, window.FindResource("StopStreamingOnly")) &&
                streamBounds == streamButton.TransformToAncestor(window).TransformBounds(new Rect(streamButton.RenderSize)),
                "Streaming did not restart with the same in-place action.");
            InteractionAssert(streaming.LastRequest is { InterpolateStream: true, OutputRate: 90, DeviceAudioOffsetMs: -150 } &&
                !interpolate.IsEnabled, "Starting with opt-in must request 90 fps and freeze the active mode.");
            var liveReopened = new MediaOutputSettingsWindow(vm) { ShowInTaskbar = false, ShowActivated = false };
            liveReopened.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), liveReopened,
                liveReopened.GetType().GetMethod("OnLoaded", KeyboardTestMembers | System.Reflection.BindingFlags.DeclaredOnly)!);
            try
            {
                liveReopened.Show();
                Visuals(liveReopened).OfType<TabControl>().First().SelectedIndex = 1;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                InteractionAssert(recording.IsRunning &&
                    liveReopened.FindName("StreamOffsetBox") is TextBox { Text: "-150", IsEnabled: false } &&
                    liveReopened.FindName("RecordOffsetBox") is TextBox { Text: "200", IsEnabled: false } &&
                    liveReopened.FindName("StreamInterpolateBox") is CheckBox { IsChecked: true, IsEnabled: false } &&
                    liveReopened.FindName("InterpolatedStreamFpsBox") is TextBox { Text: "90", Visibility: Visibility.Visible },
                    "Reopening during parallel recording must show the active 90 FPS stream, not idle defaults.");
            }
            finally { liveReopened.Close(); }
            streamButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(interpolate.IsEnabled, "Stopping must permit changing the mode again.");
            interpolate.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            streamButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(streaming.LastRequest is { InterpolateStream: false, OutputRate: 47 },
                "Restarting with opt-out must use the original 47 fps.");
            WaitReviewTask(vm.StopRecordingAsync());
            start = Start(MediaOutputKind.Recording);
            WaitReviewTask(start);
            var stopAll = (Button)window.FindName("StopAllOutputsButton");
            window.UpdateLayout();
            InteractionAssert(stopAll.IsEnabled && vm.IsRecordingMediaOutput && vm.IsStreamingMediaOutput,
                "The stop-all action must be available with both outputs running.");
            stopAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(!vm.IsRecordingMediaOutput && !vm.IsStreamingMediaOutput,
                "The visible stop-all action did not stop both outputs.");
            start = Start(MediaOutputKind.Rtmp);
            WaitReviewTask(start);
            // A canceled auto-save must stay dismissed on repeated status
            // notifications. Explicit Save remains a separate force request.
            var dismissed = Path.Combine(Path.GetTempPath(), "dismissed-recording-fixture.mp4");
            pendingPaths["parallel-output-test"] = dismissed;
            ((HashSet<string>)KeyboardField(window, "_promptedRecordingPaths")).Add(dismissed);
            WaitReviewTask((Task)KeyboardCall(window, "PromptToSaveRecordingAsync", false)!);
            InteractionAssert(!(bool)KeyboardField(window, "_savePromptOpen"),
                "A previously dismissed recording opened another auto-save dialog.");
            pendingPaths.Clear();
            // Remaining checks use the VM. Unsubscribe window save prompts
            // before FindLatest can observe unrelated user pending files.
            window.Close();
            var pending = Path.Combine(Path.GetTempPath(), "parallel-output-pending-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                File.WriteAllText(pending, "completed recording fixture");
                pendingPaths["parallel-output-test"] = pending;
                File.WriteAllText(pending + ".finalized", "");
                using (File.OpenRead(pending + ".finalized"))
                    InteractionAssert(vm.DiscardPendingRecording(pending) && !File.Exists(pending) &&
                        !pendingPaths.ContainsKey("parallel-output-test") && streaming.IsRunning,
                        "Locked marker left a successfully discarded recording in the UI or stopped the stream.");
            }
            finally { File.Delete(pending); File.Delete(pending + ".finalized"); }
            pendingPaths.Clear();
            start = Start(MediaOutputKind.Recording);
            WaitReviewTask(start);
            InteractionAssert(start.Result.Success, "The recording slot did not restart.");
            SetKeyboardField(vm, "_selectedDevice", vm.Devices.Single(d => d.Udid == otherDevice));
            InteractionAssert(vm.CanStartRecording && vm.CanStartStreaming && !vm.CanStopMediaOutput,
                "Selecting another device must expose its own recording and stream actions.");
            var duplicate = Start(MediaOutputKind.Rtmp);
            WaitReviewTask(duplicate);
            InteractionAssert(!duplicate.Result.Success && !secondStream.IsRunning && streaming.IsRunning,
                "Two devices must not take over the same stream key.");
            var secondLive = vm.StartStreamingAsync(MediaOutputKind.Rtmp, "rtmp://example.invalid/live/second", "",
                160, 160, 20, 500);
            WaitReviewTask(secondLive);
            var secondRecord = vm.StartRecordingAsync(160, 160, 20, 500);
            WaitReviewTask(secondRecord);
            InteractionAssert(secondLive.Result.Success && secondRecord.Result.Success &&
                secondStream.LastRequest is { FrameRate: 20, InterpolateStream: false } && secondRecording.LastRequest?.FrameRate == 20 &&
                recording.IsRunning && streaming.IsRunning && secondRecording.SessionHandle == 813 && secondStream.SessionHandle == 813,
                "Each mirrored device must own its own recording and live stream.");
            var firstDestination = recording.LastRequest!.Destination;
            var secondDestination = secondRecording.LastRequest!.Destination;
            InteractionAssert(firstDestination != secondDestination &&
                Path.GetFileName(secondDestination).Contains(otherDevice, StringComparison.Ordinal),
                "Each source must receive its own named recording path.");
            WaitReviewTask((Task)KeyboardCall(vm, "StopMediaOutputForSessionAsync", otherDevice, 813UL, false)!);
            InteractionAssert(secondRecording.IsRunning && secondStream.IsRunning,
                "A delayed session update must not stop outputs on the current handle.");
            WaitReviewTask((Task)KeyboardCall(vm, "StopMediaOutputForSessionAsync", otherDevice, null, false)!);
            InteractionAssert(!secondRecording.IsRunning && !secondStream.IsRunning && recording.IsRunning && streaming.IsRunning,
                "Disconnecting the second device must leave the first device recording and streaming.");
            SetKeyboardField(vm, "_selectedDevice", primary);
            WaitReviewTask(vm.StopStreamingAsync());
            InteractionAssert(vm.IsRecordingMediaOutput && !vm.CanStopStreaming,
                "Stopping streaming stopped recording.");
            WaitReviewTask(vm.StopMediaOutputAsync());
            InteractionAssert(!vm.IsMediaOutputRunning, "Stop-all left an output running.");
            // Exercise the actual camera pump with inert native callbacks. No
            // registration, camera hardware or real frame source is required.
            var originalCamera = (VirtualCameraService)KeyboardField(vm, "_virtualCamera");
            var camera = new VirtualCameraService((_, _, _) => null, (_, _, _) => 0, _ => 0, () => 0);
            try
            {
                SetKeyboardField(vm, "_virtualCamera", camera);
                SetKeyboardField(vm, "_virtualCameraSourceName", "Original iPhone");
                SetKeyboardField(vm, "_virtualCameraCapabilities", new VirtualCameraCapabilities(true, true, true, false, false, ""));
                var cameraWindow = new MediaOutputSettingsWindow(vm) { ShowInTaskbar = false, ShowActivated = false };
                cameraWindow.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), cameraWindow,
                    cameraWindow.GetType().GetMethod("OnLoaded", KeyboardTestMembers | System.Reflection.BindingFlags.DeclaredOnly)!);
                try
                {
                    cameraWindow.Show();
                    Visuals(cameraWindow).OfType<TabControl>().First().SelectedIndex = 2;
                    WaitReviewTask(camera.StartAsync(811, 160, 160, 20, CancellationToken.None));
                    SetKeyboardField(vm, "_selectedDevice", null);
                    KeyboardCall(vm, "NotifyMediaOutputStateChanged");
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(80)); cameraWindow.UpdateLayout();
                    var action = (Button)cameraWindow.FindName("StartVirtualCameraButton");
                    InteractionAssert(action.IsVisible && action.IsEnabled && Equals(action.Content, cameraWindow.FindResource("StopVirtualCamera")),
                        "A running virtual camera did not expose its stop action in the camera tab.");
                    InteractionAssert(FindVisualDescendants<TextBlock>(cameraWindow).Any(text =>
                        text.IsVisible && text.Text == vm.VirtualCameraSourceText && text.Text.Contains("Original iPhone")) &&
                        !((ComboBox)cameraWindow.FindName("VirtualCameraResolutionBox")).IsEnabled &&
                        !((ComboBox)cameraWindow.FindName("VirtualCameraFpsBox")).IsEnabled &&
                        vm.CanOpenPreviewMediaOutput,
                        "The running camera must show its own source and lock its active output format.");
                    var reopened = new MediaOutputSettingsWindow(vm, previewOnly: true)
                        { ShowInTaskbar = false, ShowActivated = false };
                    try
                    {
                        reopened.Show();
                        InteractionAssert(((TabItem)reopened.FindName("CameraTab")).IsSelected,
                            "Reopening output settings must return to the active virtual camera.");
                    }
                    finally { reopened.Close(); }
                    if (output is not null) SaveWindowRender(cameraWindow, Path.Combine(output, "camera-running.png"));
                    action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var stopping = System.Diagnostics.Stopwatch.StartNew();
                    bool Stopped() => !camera.IsRunning && !vm.IsMediaOutputTransitioning &&
                        Equals(action.Content, cameraWindow.FindResource("StartVirtualCamera"));
                    while (!Stopped() && stopping.Elapsed < TimeSpan.FromSeconds(3))
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(15));
                    InteractionAssert(Stopped(), $"Virtual camera stop did not settle. Running={camera.IsRunning}, " +
                        $"transitioning={vm.IsMediaOutputTransitioning}, button={action.Content}.");
                    Console.WriteLine($"Virtual camera stopped and the UI reset in {stopping.ElapsedMilliseconds} ms.");
                }
                finally { cameraWindow.Close(); }
            }
            finally
            {
                WaitReviewTask(camera.DisposeAsync().AsTask());
                SetKeyboardField(vm, "_virtualCamera", originalCamera);
                SetKeyboardField(vm, "_virtualCameraSourceName", null);
                SetKeyboardField(vm, "_selectedDevice", primary);
            }
            Console.WriteLine("Parallel output VM/UI passed: buttons, independent stops, source identity, exclusive virtual camera and source isolation.");
        }
        finally
        {
            if (window.IsLoaded) window.Close();
            outputs.DisposeAsync().AsTask().GetAwaiter().GetResult();
            WaitReviewTask(secondOutputs.DisposeAsync().AsTask());
            byDevice.Clear();
        }
    }

    private static void TestStopDrainsRecordingBeforePreviewDetach()
    {
        CheckStopPreviewLifetime(MediaOutputKind.Recording);
        CheckStopPreviewLifetime(MediaOutputKind.Rtmp);
    }

    private static void CheckStopPreviewLifetime(MediaOutputKind kind)
    {
        using var fixture = new CaptureReviewFixture();
        var vm = (MainViewModel)fixture.Vm;
        const string source = "preview-stop-test";
        fixture.State(source, 813);
        var device = (Models.DeviceViewModel)fixture.Device(source);
        vm.Devices.Add(device);
        SetKeyboardField(vm, "_selectedDevice", device);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new ParallelOutputSession { Drain = drain.Task };
        var recording = kind == MediaOutputKind.Recording;
        var idle = new ParallelOutputSession();
        var outputs = recording ? new MediaOutputCoordinator(pending, idle) : new MediaOutputCoordinator(idle, pending);
        var byDevice = (Dictionary<string, MediaOutputCoordinator>)KeyboardField(vm, "_deviceOutputs");
        byDevice[source] = outputs;
        WaitReviewTask(outputs.StartAsync(813,
            new(kind, "unused", 160, 160, 30, 500, FollowPreview: recording),
            new MediaOutputCapabilities(true, true, true, true, true, true, true, "libx264", "unused", "")));

        var stop = (Task)KeyboardCall(vm, "StopAsync")!;
        var waiting = !stop.IsCompleted && pending.StopRequested && fixture.Stops == 0;
        var previewHandle = vm.CurrentSessionHandle;
        drain.SetResult();
        WaitReviewTask(stop);
        InteractionAssert(waiting, "Capture teardown did not wait for media output.");
        InteractionAssert(previewHandle == (recording ? 813UL : 0UL),
            "Only a pending recording should keep the preview attached during stop.");
        InteractionAssert(!pending.IsRunning && vm.CurrentSessionHandle == 0 &&
            fixture.Stops == 1 && fixture.Destroys == 1, "Capture must stop exactly once after drain.");
    }

    private sealed class ParallelOutputSession : IMediaOutputSession
    {
        public bool IsRunning { get; private set; }
        public ulong SessionHandle { get; private set; }
        internal MediaOutputRequest? LastRequest { get; private set; }
        public event Action<string, bool>? StatusChanged;
        public Task StartAsync(ulong handle, MediaOutputRequest request, MediaOutputCapabilities capabilities,
            CancellationToken cancellationToken = default)
        {
            IsRunning = true;
            SessionHandle = handle;
            LastRequest = request;
            StatusChanged?.Invoke("started", false);
            return Task.CompletedTask;
        }
        internal Task Drain { get; init; } = Task.CompletedTask;
        internal bool StopRequested { get; private set; }
        public async Task StopAsync()
        {
            StopRequested = true;
            await Drain;
            IsRunning = false;
            SessionHandle = 0;
            StatusChanged?.Invoke("Stopped", false);
        }
        public ValueTask DisposeAsync() => new(StopAsync());
    }
}
