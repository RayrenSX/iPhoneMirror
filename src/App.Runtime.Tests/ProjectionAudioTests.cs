using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    // Explicit hardware test. Keep the listener isolated from saved user settings
    // and verify that a physical volume change does not unmute local playback.
    private static int RunUsbVolumeLive()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var vm = new MainViewModel();
        var core = (NativeCore)KeyboardField(vm, "_core");
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        try
        {
            var info = core.GetDevices(true).Single(d => d.ConnectionType == "USB");
            var device = DeviceViewModel.FromNative(info, DeviceAppearance.Unknown);
            SetKeyboardField(vm, "_selectedDevice", device);
            var state = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateDeviceState", device)!;
            state.UsbVolumeButtons = true;
            state.AudioOnDevice = false;
            state.Volume = 50;
            state.PlayAudio = false;
            SetKeyboardField(vm, "_playbackVolume", 50d);
            SetKeyboardField(vm, "_playAudio", false);
            var created = core.CreateDeviceSession(device.Udid, 0, 0, 60, false, .5);
            InteractionAssert(created.Success, created.Message);
            sessions.SetHandle(state, created.Handle);
            var monitors = (Dictionary<string, UsbVolumeMonitor>)KeyboardField(vm, "_usbVolumeMonitors");
            try
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                var announced = false;
                while (started.Elapsed < TimeSpan.FromSeconds(120))
                {
                    var status = core.GetDeviceSessionStatus(created.Handle!);
                    KeyboardCall(vm, "ObserveCaptureSession", state, status);
                    if (!announced && monitors.ContainsKey(device.Udid))
                    {
                        Console.WriteLine("USB audio active. Press a device volume button.");
                        announced = true;
                    }
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                    if (vm.UsbVolumeUnavailable) throw new IOException("Volume observer unavailable.");
                    if (state.Volume == 50) continue;
                    InteractionAssert(state.Volume == vm.PlaybackVolume && !vm.PlayAudio && !state.PlayAudio,
                        "Device volume did not match the preview slider or changed mute.");
                    var monitor = monitors[device.Udid];
                    state.UsbVolumeButtons = false;
                    KeyboardCall(vm, "ObserveCaptureSession", state, status);
                    WaitReviewTask(monitor.Completion, TimeSpan.FromSeconds(8));
                    InteractionAssert(!monitors.ContainsKey(device.Udid), "Disabled monitor still attached.");
                    Console.WriteLine($"PASS USB volume 50% -> {state.Volume}%, mute preserved, observer stopped.");
                    return 0;
                }
                throw new TimeoutException("No USB volume change detected.");
            }
            finally { WaitReviewTask(sessions.StopAndDestroyAsync(state), TimeSpan.FromSeconds(60)); }
        }
        finally
        {
            WaitReviewTask(vm.ShutdownAsync(), TimeSpan.FromSeconds(60));
            app.Shutdown();
        }
    }

    private static int RunProjectionAudioTests(string output)
    {
        Directory.CreateDirectory(output);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        typeof(LocalizationService).GetMethod("ApplyLanguage", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, ["zh-CN", false, true]);
        var store = new UpdateSettingsStore(Path.Combine(Path.GetFullPath(output), "settings.json"));
        SetKeyboardField(app, "_settingsStore", store);
        SetApplicationDisplayMode(app, ApplicationDisplayMode.Complete);
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false, prepareToShow: window =>
            PlaceOnReviewScreen(window, "Mirract QA - Projection settings"));
        try
        {
            var vm = (MainViewModel)KeyboardField(main, "_viewModel");
            var wired = DeviceViewModel.FromNative(new NativeDeviceInfo
            {
                Udid = "projection-audio-usb-fixture", Name = "iPhone", ProductType = "iPhone13,1",
                OsVersion = "17.7", State = ConnectionState.Ready,
            }, DeviceAppearance.Unknown);
            var wireless = DeviceViewModel.FromNative(new NativeDeviceInfo
            {
                Udid = "airplay://projection-audio-fixture", Name = "iPhone AirPlay", State = ConnectionState.Ready,
            }, DeviceAppearance.Unknown);
            void Select(DeviceViewModel? device)
            {
                SetKeyboardField(vm, "_selectedDevice", device);
                KeyboardCall(vm, "OnPropertyChanged", nameof(vm.SelectedDevice));
                KeyboardCall(vm, "NotifyProjectionAudio");
                AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            }

            ((RadioButton)main.FindName("ProjectionSettingsTab")).IsChecked = true;
            KeyboardCall(main, "SetSettingsPanelVisible", true);
            Select(wired);
            var mainControls = FindVisualDescendants<ProjectionAudioSettings>(
                (ScrollViewer)main.FindName("ProjectionSettingsScrollViewer")).Single();
            var floating = new ProjectionSettingsWindow(vm,
                () => Task.CompletedTask, () => Task.CompletedTask, () => Task.CompletedTask,
                () => Task.CompletedTask, () => { }) { Owner = main, ShowInTaskbar = false };
            floating.Show();
            try
            {
                var floatingControls = FindVisualDescendants<ProjectionAudioSettings>(floating).Single();
                var obsPanel = FindVisualDescendants<BluetoothObsSettings>(main).Single();
                var floatingObsPanel = FindVisualDescendants<BluetoothObsSettings>(floating).Single();
                foreach (var panel in new[] { obsPanel, floatingObsPanel })
                    InteractionAssert(!FindVisualDescendants<Button>(panel).Any(button => button.IsVisible),
                        "The idle OBS panel should show instructions and the toggle only.");
                InteractionAssert(obsPanel.IsVisible && floatingObsPanel.IsVisible &&
                    FindVisualDescendants<CheckBox>(obsPanel).Single().IsEnabled == false,
                    "Both settings entrances must show OBS even before USB capture starts.");
                T Control<T>(ProjectionAudioSettings panel, string name) where T : FrameworkElement =>
                    (T)panel.FindName(name);
                var route = Control<ListBox>(mainControls, "RoutePicker");
                var floatingRoute = Control<ListBox>(floatingControls, "RoutePicker");
                var buffer = Control<ComboBox>(mainControls, "BufferPicker");
                var sync = Control<CheckBox>(floatingControls, "LipSyncCheckBox");
                var volume = Control<Slider>(floatingControls, "VolumeSlider");
                var mainWindowsAudio = Control<StackPanel>(mainControls, "WindowsAudioControls");
                var floatingWindowsAudio = Control<StackPanel>(floatingControls, "WindowsAudioControls");
                void AssertRouteHint(string key, Visibility expected)
                {
                    foreach (var panel in new[] { mainControls, floatingControls })
                    {
                        var hint = Control<TextBlock>(panel, "RouteHint");
                        InteractionAssert(hint.Text == LocalizationService.Get(key) && hint.Visibility == expected,
                            $"Expected {key} to be {expected}. Got '{hint.Text}' ({hint.Visibility}).");
                    }
                }
                InteractionAssert(route.IsEnabled && route.SelectedIndex == 0 && buffer.Items.Count == 4,
                    "USB defaults must expose Windows audio with four buffer options.");
                var buttons = Control<CheckBox>(mainControls, "UsbVolumeCheckBox");
                InteractionAssert(buttons.IsVisible && buttons.IsChecked == false,
                    "USB log observation must require an explicit opt-in.");

                app.IsUiPreviewMode = false;
                try
                {
                    buffer.SelectedIndex = 1;
                    sync.IsChecked = true;
                    buttons.IsChecked = true;
                }
                finally { app.IsUiPreviewMode = true; }
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                InteractionAssert(store.Load().DeviceVideoPreferences[wired.Udid] is
                    { AudioBuffer: ProjectionAudioBuffer.Low, SyncAudioPreview: true, UsbVolumeButtons: true } &&
                    Control<CheckBox>(floatingControls, "UsbVolumeCheckBox").IsChecked == true &&
                    Control<CheckBox>(mainControls, "LipSyncCheckBox").IsChecked == true,
                    "Timing controls must persist and synchronize between settings entrances.");

                void CheckObs(bool enabled, string status)
                {
                    foreach (var panel in new[] { obsPanel, floatingObsPanel })
                        InteractionAssert(FindVisualDescendants<CheckBox>(panel).Single().IsEnabled == enabled &&
                            FindVisualDescendants<TextBlock>(panel).Any(t => t.IsVisible && t.Text == LocalizationService.Get(status)),
                            $"OBS switch or status mismatch for {status}.");
                }
                CheckObs(false, "BluetoothObsOff");
                foreach (var hidden in new[] { true, false })
                {
                    app.RefreshInterfaceDescriptionVisibility(hidden);
                    foreach (var panel in new[] { mainControls, floatingControls })
                        InteractionAssert(Control<TextBlock>(panel, "UsbVolumeHelp").Visibility ==
                            (hidden ? Visibility.Collapsed : Visibility.Visible) &&
                            Control<CheckBox>(panel, "UsbVolumeCheckBox").IsVisible,
                            "Hiding descriptions must preserve the USB volume switch in both windows.");
                }
                app.RefreshInterfaceDescriptionVisibility(hidden: true);
                route.SelectedIndex = 1;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                InteractionAssert(!vm.HasCaptureSession, "Expected a device without a running capture.");
                CheckObs(true, "BluetoothObsAvailable");
                KeyboardCall(vm, "NotifyProjectionAudio");
                CheckObs(true, "BluetoothObsAvailable");
                InteractionAssert(floatingRoute.SelectedIndex == 1 && floatingRoute.IsEnabled &&
                    mainWindowsAudio.Visibility == Visibility.Collapsed &&
                    floatingWindowsAudio.Visibility == Visibility.Collapsed &&
                    !volume.IsVisible && !sync.IsVisible,
                    "Phone-only routing must collapse Windows audio controls in both entrances.");
                floatingControls.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(350));
                SaveWindowRender(floating, Path.Combine(output, "projection-audio-phone-only.png"));

                route.SelectedIndex = 0;
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                CheckObs(false, "BluetoothObsOff");
                AssertRouteHint("ProjectionAudioWindowsHint", Visibility.Collapsed);
                InteractionAssert(vm.SettingsStatus != LocalizationService.Get("ProjectionAudioWindowsRequested"),
                    "Changing output must not put a playback confirmation below GPU settings.");
                foreach (Window surface in new Window[] { main, floating })
                {
                    var description = FindVisualDescendants<TextBlock>(surface).Single(t =>
                        System.Windows.Data.BindingOperations.GetBinding(t, TextBlock.TextProperty)?.Path.Path == "VideoSettingsDescription");
                    KeyboardCall(vm, "SetSettingsStatus", "StatusDefaultSettings", Array.Empty<object>());
                    InteractionAssert(description.Visibility == Visibility.Collapsed, "Video description ignored hidden setting.");
                    app.RefreshInterfaceDescriptionVisibility(hidden: false);
                    InteractionAssert(description.Visibility == Visibility.Visible, "Video description did not return.");
                    app.RefreshInterfaceDescriptionVisibility(hidden: true);
                    KeyboardCall(vm, "SetSettingsStatus", "SetupSaveFailed", Array.Empty<object>());
                    InteractionAssert(vm.VideoSettingsFeedbackVisibility == Visibility.Visible, "Video errors must stay visible.");
                    KeyboardCall(vm, "SetRawSettingsStatus", string.Empty);
                }
                InteractionAssert(floatingRoute.SelectedIndex == 0 &&
                    mainWindowsAudio.Visibility == Visibility.Visible &&
                    floatingWindowsAudio.Visibility == Visibility.Visible &&
                    volume.IsEnabled && buffer.SelectedIndex == 1 && sync.IsChecked == true,
                    "Returning to Windows must show the controls with their previous preferences.");

                floatingControls.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(350));
                SaveWindowRender(floating, Path.Combine(output, "projection-audio.png"));
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    ThemeService.Apply(theme);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(220));
                    foreach (var panel in new[] { mainControls, floatingControls })
                    {
                        panel.BringIntoView();
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
                        panel.UpdateLayout();
                        var picker = Control<ComboBox>(panel, "BufferPicker");
                        var toggle = Control<CheckBox>(panel, "LipSyncCheckBox");
                        var label = FindVisualDescendants<TextBlock>(picker).First(t =>
                            t.Text == LocalizationService.Get("ProjectionAudioBuffer"));
                        var syncLabel = (TextBlock)toggle.Content;
                        InteractionAssert(Math.Abs(label.TranslatePoint(default, panel).X -
                            syncLabel.TranslatePoint(default, panel).X) < 2, "Buffer and sync rows do not align.");
                        var window = Window.GetWindow(panel);
                        var file = Path.Combine(output, $"audio-{theme}-{(panel == mainControls ? "main" : "floating")}.png");
                        SaveWindowRender(window, file);
                        var start = panel.TranslatePoint(default, window);
                        File.WriteAllText(Path.ChangeExtension(file, ".bounds"),
                            $"{(int)start.X} {(int)start.Y} {(int)panel.ActualWidth} {(int)panel.ActualHeight}");
                    }
                }


                app.RefreshInterfaceDescriptionVisibility(hidden: true);
                AssertRouteHint("ProjectionAudioWindowsHint", Visibility.Collapsed);
                var capture = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateDeviceState", wired)!;
                capture.IsStarting = true;
                Select(wired);
                AssertRouteHint("ProjectionAudioBusyHint", Visibility.Visible);
                capture.IsStarting = false;

                Select(wireless);
                InteractionAssert(!buttons.IsVisible && !vm.UsbVolumeButtons,
                    "AirPlay must not borrow a USB volume observer.");
                InteractionAssert(!route.IsEnabled && volume.IsEnabled && buffer.IsEnabled &&
                    route.SelectedIndex == 0 && buffer.SelectedIndex == 0,
                    "AirPlay must keep Windows playback controls and use independent preferences.");
                floatingControls.BringIntoView();
                AdvanceDispatcher(TimeSpan.FromMilliseconds(350));
                SaveWindowRender(floating, Path.Combine(output, "projection-audio-airplay.png"));
                AssertRouteHint("ProjectionAudioAirPlayHint", Visibility.Visible);
                app.RefreshInterfaceDescriptionVisibility(hidden: false);
                AssertRouteHint("ProjectionAudioAirPlayHint", Visibility.Visible);
                app.RefreshInterfaceDescriptionVisibility(hidden: true);
                CheckPreviewAudioPersistence(app, store, vm, wired, wireless, volume,
                    Control<Slider>(mainControls, "VolumeSlider"));
                Select(null);
                AssertRouteHint("StatusWaitingDevice", Visibility.Visible);
                InteractionAssert(!route.IsEnabled && !buffer.IsEnabled && obsPanel.IsVisible && floatingObsPanel.IsVisible,
                    "Without a source, OBS setup must stay visible while device-specific controls are disabled.");
                if (int.TryParse(Environment.GetEnvironmentVariable("MIRRACT_REVIEW_OBS_SECONDS"), out var seconds) &&
                    seconds is > 0 and <= 60)
                {
                    floating.Hide();
                    obsPanel.BringIntoView();
                    AdvanceDispatcher(TimeSpan.FromSeconds(seconds));
                }
            }
            finally { floating.Close(); }
            Console.WriteLine("PASS projection audio settings, source gating, state synchronization and persistence");
            return 0;
        }
        finally
        {
            CloseWorkspaceTestWindow(main);
            app.Shutdown();
        }
    }

    private static void CheckPreviewAudioPersistence(App app, UpdateSettingsStore store, MainViewModel vm,
        DeviceViewModel wired, DeviceViewModel wireless, Slider floating, Slider main)
    {
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        var legacy = new DeviceCaptureState { Udid = wired.Udid, PlayAudio = false };
        new DeviceVideoPreferences(0, 0, 60, DecoderPreference.Auto).Apply(legacy);
        InteractionAssert(legacy.Volume == 100 && !legacy.PlayAudio,
            "Old preferences must retain the default volume and secondary-window mute policy.");
        app.IsUiPreviewMode = false;
        try
        {
            KeyboardCall(vm, "SetSelectedDevice", wired, false);
            floating.Value = 33;
            floating.Value = 12.5;
            vm.PlayAudio = false;
            InteractionAssert(main.Value == 12.5, "Both settings windows must reflect the last slider value.");
            KeyboardCall(vm, "SetSelectedDevice", wireless, false);
            InteractionAssert(vm.PlaybackVolume == 100 && vm.PlayAudio,
                "A new sender must not inherit another device's low volume or mute.");
            main.Value = 0;
            vm.PlayAudio = false;
            vm.PlayAudio = true;
            var immediate = MainViewModel.CreateWirelessDeviceState(wireless, true);
            InteractionAssert(immediate.Volume == 0 && immediate.PlayAudio,
                "An immediate reconnect must retain zero volume independently of mute.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(600));
            var saved = store.Load();
            InteractionAssert(saved.DeviceVideoPreferences[wired.Udid] is
                { PlaybackVolume: 12.5, PlayAudio: false, AudioBuffer: ProjectionAudioBuffer.Low, UsbVolumeButtons: true } &&
                saved.DeviceVideoPreferences[wireless.Udid] is { PlaybackVolume: 0, PlayAudio: true },
                "Changing devices during a slider save must preserve both devices and unrelated settings.");

            main.Value = 18.75;
            vm.PlayAudio = false;
            KeyboardCall(vm, "FlushPreviewAudioSettings");
            app.RestoreUpdateSettings(store.Load());
            sessions.Remove(wireless.Udid);
            sessions.Remove(wired.Udid);
            KeyboardCall(vm, "SetSelectedDevice", wired, false);
            InteractionAssert(vm.PlaybackVolume == 12.5 && !vm.PlayAudio &&
                main.Value == 12.5 && floating.Value == 12.5, "USB preferences did not survive reload.");
            sessions.Remove(wired.Udid);
            var independent = (DeviceCaptureState)KeyboardCall(vm, "GetOrCreateIndependentDeviceState", wired)!;
            InteractionAssert(independent.Volume == 12.5 && !independent.PlayAudio,
                "Independent and CoreDevice starts must restore the device's playback preferences.");
            var reconnect = MainViewModel.CreateWirelessDeviceState(wireless, true);
            InteractionAssert(reconnect.Volume == 18.75 && !reconnect.PlayAudio,
                "AirPlay must restore the final slider and mute changes on shutdown.");
            app.RestoreUpdateSettings(saved);
            var second = MainViewModel.CreateWirelessDeviceState(wireless, false);
            InteractionAssert(!second.PlayAudio && DeviceVideoPreferences.From(second).PlayAudio == true,
                "Muting a secondary sender automatically must not overwrite its explicit preference.");
        }
        finally { app.IsUiPreviewMode = true; }
    }

    private static void PlaceOnReviewScreen(Window window, string title)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("MIRRACT_REVIEW_SIDE_X"), out var x)) return;
        window.Title = title;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(() =>
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            _ = WorkspaceSetWindowPos(handle, 0, x, 70, 0, 0, 0x15);
        });
    }
}
