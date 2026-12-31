using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunKeyboardMappingInteractionTests(string output, bool lifecycleOnly = false)
    {
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, IsUiPreviewMode = true };
        app.InitializeComponent();
        try
        {
            TestMappingWithLegacyDevicePreferences(app, output);
            if (!lifecycleOnly)
            {
                TestMappingCaptureTransactions(); TestMappingWindowsKeyChords(); TestMappingVisualCoordinates();
                TestGameButtonPicking();
                TestMappingNativePreviewFocus(app); TestMappingOverlayInteraction(app, output);
            }
            TestMappingSurfaceLifecycle(app);
            Console.WriteLine("PASS keyboard mapping interaction suite and fixture cleanup.");
            return 0;
        }
        finally { app.Shutdown(); }
    }

    private static void TestMappingWithLegacyDevicePreferences(App app, string output)
    {
        const string legacy = """
            {
              "DeviceVideoPreferences": {
                "Test-Phone": { "Width": 720, "Height": 1280, "FrameRate": 30, "Decoder": 0 },
                "test-phone": { "Width": 1080, "Height": 1920, "FrameRate": 60, "Decoder": 0, "UsbProjectionMode": 0 },
                "other-phone": { "Width": 540, "Height": 960, "FrameRate": 24, "Decoder": 0 }
              },
              "IndependentWindowLayouts": {
                "Test-Phone": { "Width": 300, "Height": 600 },
                "test-phone": { "Width": 320, "Height": 640, "Fixed": true }
              },
              "IndependentWindowStartupMode": 1,
              "IndependentWindowLayoutSchema": 1
            }
            """;
        var snapshot = app.UpdateSettings.Clone();
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var originalStore = KeyboardField(app, "_settingsStore");
        try
        {
            var raw = JsonSerializer.Deserialize<UpdateSettings>(legacy)!;
            app.UpdateSettings.DeviceVideoPreferences = raw.DeviceVideoPreferences;
            var vm = (ViewModels.MainViewModel)KeyboardField(main, "_viewModel");
            vm.ManageKeyboardMappingCommand.Execute(null);
            var manager = (KeyboardMappingWindow)KeyboardField(main, "_mappingWindow");
            var enabled = (CheckBox)manager.FindName("EnabledBox");
            var suppress = (CheckBox)manager.FindName("SuppressBox");
            var error = (TextBlock)manager.FindName("ErrorText");
            MappingAssert(manager.MappingRoot.IsVisible && !enabled.IsChecked.GetValueOrDefault(),
                "The production keyboard mapping command did not open an initially disabled manager.");

            MappingAssert(manager.ProfilePage.IsVisible, "Missing profile library.");
            manager.AddProfileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var blockedPath = Path.Combine(output, "block-mapping-save");
            File.WriteAllText(blockedPath, "fixture");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blockedPath, "settings.json")));
            var previous = app.UpdateSettings;
            app.IsUiPreviewMode = false;
            enabled.IsChecked = true;
            enabled.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(ReferenceEquals(previous, app.UpdateSettings) &&
                ReferenceEquals(raw.DeviceVideoPreferences, app.UpdateSettings.DeviceVideoPreferences) &&
                !app.UpdateSettings.KeyboardMapping.Enabled && enabled.IsChecked == false && error.Text.Length > 0,
                "Failed mapping save must restore the toggle without replacing unrelated settings.");

            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(output, "mapping-save-retry.json")));
            enabled.IsChecked = true;
            enabled.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(app.UpdateSettings.KeyboardMapping.Enabled && error.Text.Length == 0,
                "Enabling keyboard mapping must save even with legacy device preferences.");
            suppress.IsChecked = !suppress.IsChecked.GetValueOrDefault();
            suppress.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(app.UpdateSettings.KeyboardMapping.SuppressOriginalKey == suppress.IsChecked && error.Text.Length == 0,
                "Changing original-key suppression did not save.");
            manager.Close();
            vm.ManageKeyboardMappingCommand.Execute(null);
            var reopened = (KeyboardMappingWindow)KeyboardField(main, "_mappingWindow");
            MappingAssert(reopened.MappingRoot.IsVisible && ((CheckBox)reopened.FindName("EnabledBox")).IsChecked == true,
                "The manager did not restore its saved switch after reopening.");
            KeyboardCall(reopened, "SwitchTo", reopened.Profiles.Current);
            ((CheckBox)reopened.FindName("EnabledBox")).IsChecked = false;
            ((CheckBox)reopened.FindName("EnabledBox")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(!app.UpdateSettings.KeyboardMapping.Enabled, "Disabling keyboard mapping did not save.");
            reopened.Close();
            var saved = new UpdateSettingsStore(Path.Combine(output, "mapping-save-retry.json")).Load();
            MappingAssert(!saved.KeyboardMapping.Enabled && saved.DeviceVideoPreferences.Count == 2 &&
                saved.DeviceVideoPreferences["TEST-PHONE"].Width == 1080,
                "A successful mapping retry must persist both the toggle and normalized device preferences.");

            var path = Path.Combine(output, "legacy-device-preferences.json");
            File.WriteAllText(path, legacy);
            var store = new UpdateSettingsStore(path);
            var loaded = store.Load(out var readFailed, persistMigrations: false);
            MappingAssert(!readFailed && File.ReadAllText(path) == legacy &&
                loaded.DeviceVideoPreferences.Count == 2 && loaded.DeviceVideoPreferences["TEST-PHONE"].Width == 1080 &&
                loaded.DeviceVideoPreferences["OTHER-PHONE"].Width == 540 &&
                loaded.IndependentWindowLayouts.Count == 1 && loaded.IndependentWindowLayouts["TEST-PHONE"].Fixed,
                "Reading legacy device settings did not retain the last entry and unrelated devices.");
            loaded.DeviceVideoPreferences["TEST-PHONE"] = loaded.DeviceVideoPreferences["test-phone"] with { Width = 900 };
            MappingAssert(loaded.Clone().DeviceVideoPreferences.Count == 2,
                "An update using another casing recreated the duplicate entry.");
            store.Load();
            var repaired = JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(path))!;
            MappingAssert(repaired.DeviceVideoPreferences.Count == 2 && repaired.IndependentWindowLayouts.Count == 1,
                "The legacy device settings repair did not persist.");
            Console.WriteLine("PASS keyboard mapping opens, saves, closes and reopens with case-duplicate legacy device settings.");
        }
        finally
        {
            app.IsUiPreviewMode = true;
            SetKeyboardField(app, "_settingsStore", originalStore);
            (KeyboardField(main, "_mappingWindow") as Window)?.Close();
            app.RestoreUpdateSettings(snapshot);
            CloseWorkspaceTestWindow(main);
        }
    }

    private static void TestGameButtonPicking()
    {
        var surface = new MappingPreviewSurface(1, 1, "fixture", 1, 1120, 800, 0, 0, 0, true, false);
        var profile = new KeyboardMappingSettings { Enabled = true, Game = new() { Enabled = true } };
        KeyboardMappingEntry? result = null;
        var mapping = new KeyboardMappingWindow(profile, next => { profile = next.Clone(); return null; },
            _ => null, _ => null, () => { }, () => "MappingReady",
            beginPick: (_, complete) => { complete(result); return null; }, previewSurface: () => surface);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            mapping.Show();
            var unbound = LocalizationService.Get("GameButtonUnbound");
            MappingAssert(!mapping.ClearLeftButton.IsEnabled && !mapping.ClearRightButton.IsEnabled &&
                mapping.LeftButtonTarget.Text == unbound && mapping.RightButtonTarget.Text == unbound,
                "Both mouse buttons should start unbound.");

            result = new() { X = .037, Y = .956, DeviceCoordinates = true };
            Click(mapping.PickLeftButton);
            result = new() { X = .25, Y = .42 };
            Click(mapping.PickRightButton);
            var right = surface.ToDevice(.25, .42);
            MappingAssert(profile.Game.LeftButton is { X: .037, Y: .956 } &&
                profile.Game.RightButton is { } target && target.X == right.X && target.Y == right.Y &&
                mapping.ClearLeftButton.IsEnabled && mapping.ClearRightButton.IsEnabled,
                "Picking must preserve device coordinates and transform preview coordinates exactly once.");

            var saved = profile;
            result = null;
            Click(mapping.PickLeftButton);
            MappingAssert(ReferenceEquals(profile, saved) && mapping.IsVisible && !mapping.IsEditing,
                "Cancelling a new pick should restore the manager without saving.");
            Click(mapping.ClearLeftButton);
            MappingAssert(profile.Game.LeftButton is null && profile.Game.RightButton == saved.Game.RightButton &&
                mapping.LeftButtonTarget.Text == unbound && !mapping.ClearLeftButton.IsEnabled &&
                mapping.RightButtonTarget.Text != unbound && mapping.ClearRightButton.IsEnabled,
                "Clearing the left button changed the right binding or left stale controls.");
            Click(mapping.ClearRightButton);
            MappingAssert(profile.Game.RightButton is null && profile.Game.Enabled && !mapping.ClearRightButton.IsEnabled,
                "Clearing the right button should leave joystick and camera controls enabled.");
        }
        finally { mapping.Close(); }
    }

    private static void ActivateMappingTestWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        window.Activate(); MappingSetForeground(hwnd);
        if (MappingGetForeground() != hwnd)
        {
            // An unattended test launcher may not own the foreground queue.
            // Briefly attach for the explicit activation, then detach before
            // any input assertions. Production focus checks stay unchanged.
            var foregroundThread = MappingWindowThread(MappingGetForeground(), out _);
            var currentThread = MappingCurrentThread();
            var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                MappingAttachInput(currentThread, foregroundThread, true);
            try { if (attached) { window.Activate(); MappingSetForeground(hwnd); } }
            finally { if (attached) MappingAttachInput(currentThread, foregroundThread, false); }
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (MappingGetForeground() != hwnd)
            Console.WriteLine($"FOCUS WAIT: test window {hwnd}, foreground {MappingGetForeground()}, enabled={MappingIsEnabled(hwnd)}. Activate the test window to continue.");
        while (MappingGetForeground() != hwnd && clock.Elapsed.TotalSeconds < 30)
            AdvanceDispatcher(TimeSpan.FromMilliseconds(10));
        MappingAssert(MappingGetForeground() == hwnd,
            $"Test could not acquire foreground: expected {hwnd}, actual {MappingGetForeground()}; another window owns keyboard input.");
    }
    private static void TestMappingNativePreviewFocus(App app)
    {
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        main.ShowInTaskbar = true;
        main.Title = "Keyboard mapping interaction test";
        var mainHandle = new WindowInteropHelper(main).Handle;
        var host = KeyboardField(main, "MainPreviewHost");
        using var native = new HwndSource(new HwndSourceParameters("Mapping native focus regression")
        { ParentWindow = mainHandle, WindowStyle = 0x50000000, Width = 100, Height = 100 });
        var manager = new KeyboardMappingWindow(new(), _ => null, _ => null, _ => null, () => { }, () => "MappingOff")
            { Owner = main, ShowInTaskbar = true };
        try
        {
            // Reproduce the real native-child/WPF-logical-focus split, with a
            // manager still open and the settings panel still visible.
            SetKeyboardField(host, "_window", native.Handle);
            SetKeyboardField(main, "_mappingWindow", manager);
            SetKeyboardField(main, "_isSettingsPanelVisible", true);
            manager.Show(); AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
            MappingAssert(!(bool)KeyboardCall(main, "MappingFocusAllows")!, "Active manager did not pause mappings.");
            ActivateMappingTestWindow(main);
            System.Windows.Input.Keyboard.ClearFocus();
            MappingSetFocus(native.Handle);
            MappingAssert((bool)KeyboardCall(main, "MappingFocusAllows")!,
                "Native preview remained paused by null WPF focus, visible settings or inactive manager.");
            ActivateMappingTestWindow(manager);
            MappingAssert(!(bool)KeyboardCall(main, "MappingFocusAllows")!, "Returning to settings failed to pause mappings.");
            ActivateMappingTestWindow(main); MappingSetFocus(native.Handle);
            MappingAssert((bool)KeyboardCall(main, "MappingFocusAllows")!, "Mapping did not recover after returning to native preview.");
            Console.WriteLine("PASS actual native-child focus with null WPF focus, open inactive manager, visible settings and repeated focus transitions.");
        }
        finally
        {
            SetKeyboardField(main, "_mappingWindow", null);
            SetKeyboardField(host, "_window", (nint)0);
            manager.Close(); CloseWorkspaceTestWindow(main);
        }
    }
    private static void TestMappingCaptureTransactions()
    {
        var capture = new KeyboardMappingCapture();
        var callbacks = new Queue<Action>();
        var observed = new List<MappedKey>();
        foreach (var key in new[] { MappingTestKey, new MappedKey(0x5B, 0x5B, true), new MappedKey(0xA4, 0x38, false),
            new MappedKey(0x0D, 0x1C, true), new MappedKey(0x1B, 1, false) })
        {
            capture.Begin(observed.Add);
            var count = observed.Count;
            MappingAssert(capture.Process(key, true, true, callbacks.Enqueue), "Capture leaked down.");
            MappingAssert(capture.Process(key, true, true, callbacks.Enqueue), "Capture leaked repeat.");
            MappingAssert(observed.Count == count && capture.Waiting, "Capture completed before release.");
            MappingAssert(capture.Process(key, false, true, callbacks.Enqueue), "Capture leaked release.");
            callbacks.Dequeue()();
            MappingAssert(observed.Count == count + 1 && observed[^1] == key && !capture.Waiting && !capture.HasHeldKeys,
                "Capture did not transition to a confirmed key.");
        }
        capture.Begin(observed.Add);
        capture.Process(MappingTestKey, true, true, callbacks.Enqueue);
        capture.Process(MappingTestKey, false, true, callbacks.Enqueue);
        var before = observed.Count;
        capture.Cancel();
        capture.Begin(observed.Add);
        callbacks.Dequeue()();
        MappingAssert(observed.Count == before && capture.Waiting, "A stale dispatcher capture completed a newer transaction.");
        // WPF activation can move away from the editor while a physical key
        // is held. The paired release must still complete the transaction.
        capture.Process(MappingTestKey, true, true, callbacks.Enqueue);
        MappingAssert(capture.Process(MappingTestKey, false, false, callbacks.Enqueue),
            "Capture lost a release after focus moved away from the editor.");
        callbacks.Dequeue()();
        MappingAssert(observed.Count == before + 1 && observed[^1] == MappingTestKey && !capture.Waiting,
            "Capture did not complete after focus moved away from the editor.");
        capture.Begin(observed.Add);
        capture.Process(MappingTestKey, true, true, callbacks.Enqueue);
        capture.Cancel();
        MappingAssert(capture.Process(MappingTestKey, false, false, callbacks.Enqueue) && !capture.HasHeldKeys,
            "Deactivation lost the captured key's paired release.");
        var keys = new KeyboardMappingKeyState();
        keys.Process(MappingTestKey, true, false, true, false, true, [MappingEntry()]);
        keys.Disable();
        MappingAssert(keys.Process(MappingTestKey, true, false, false, false, false, []).Suppress,
            "Disabling mappings leaked a suppressed autorepeat before release.");
        MappingAssert(keys.HasSuppressedKeys && keys.Process(MappingTestKey, false, false, false, false, false, []).Suppress &&
            !keys.HasSuppressedKeys, "Disabling mappings leaked a suppressed key's release.");
        keys.Process(MappingTestKey, true, false, true, false, false, [MappingEntry()]);
        keys.Disable();
        MappingAssert(keys.Process(MappingTestKey, true, false, true, false, false, [MappingEntry()]).Mapping is not null,
            "A release while the hook was uninstalled poisoned the next enable.");
        Console.WriteLine("PASS capture release, repeat, Win/Alt/Esc/numpad, stale dispatcher callbacks, cancellation and disable pairing.");
    }

    private static void TestMappingWindowsKeyChords()
    {
        foreach (var win in new[] { new MappedKey(0x5B, 0x5B, true), new MappedKey(0x5C, 0x5C, true) })
        {
            var entry = MappingEntry() with { Key = win };
            var state = new KeyboardMappingWindowsKey();
            var replays = new List<MappedKey[]>();
            bool Replay(MappedKey[] keys) { replays.Add(keys); return true; }
            MappingAssert(state.Process(win, true, true, false, [entry], Replay).Suppress, "Win down opened Start.");
            MappingAssert(state.Process(win, true, true, false, [entry], Replay).Mapping is null, "Win repeat executed.");
            var up = state.Process(win, false, true, false, [entry], Replay);
            MappingAssert(up.Suppress && up.Mapping == entry && !state.HasHeldKey && replays.Count == 0,
                "Standalone Win did not execute once with paired suppression.");
            foreach (var chord in new[] { new MappedKey(0x44, 0x20, false), new MappedKey(0x09, 0x0F, false),
                new MappedKey(0x4C, 0x26, false), new MappedKey(0x41, 0x1E, false) })
            {
                state.Process(win, true, true, false, [entry], Replay);
                var result = state.Process(chord, true, true, true, [entry], Replay);
                MappingAssert(result.Suppress && result.Mapping is null && replays[^1].SequenceEqual(new[] { win, chord }),
                    "Win chord was not handed back as an ordered Windows chord.");
                MappingAssert(!state.Process(chord, false, true, true, [entry], Replay).Suppress, "Chord release was lost.");
                up = state.Process(win, false, true, false, [entry], Replay);
                MappingAssert(!up.Suppress && up.Mapping is null, "Win+D/Tab/L/letter executed a standalone mapping.");
            }
            state.Process(win, true, true, false, [entry], Replay);
            state.Cancel();
            up = state.Process(win, false, false, false, [], Replay);
            MappingAssert(up.Suppress && up.Mapping is null && !state.HasHeldKey, "Focus/disable cancellation lost Win state.");
        }
        Console.WriteLine("PASS left/right Win standalone, repeat, D/Tab/L/letter chord replay policy, cancellation and release. No secure OS shortcut was injected.");
    }

    private static void TestMappingVisualCoordinates()
    {
        var rect = PreviewCoordinateMapper.ContentRect(800, 600, 1000, 2000);
        MappingAssert(rect == new Rect(250, 0, 300, 600), "Portrait letterbox bounds wrong.");
        MappingAssert(PreviewCoordinateMapper.Normalize(249, 300, 800, 600, 1000, 2000) is null,
            "A black bar became a touch position.");
        var center = PreviewCoordinateMapper.Normalize(400, 300, 800, 600, 1000, 2000);
        MappingAssert(center == (.5, .5), "Content center is not device center.");
        foreach (var dimensions in new[] { (1170u, 2532u), (2532u, 1170u), (1668u, 2388u), (2388u, 1668u) })
        foreach (var rotation in new[] { 0, 1, 2, 3 })
        foreach (var direction in Enum.GetValues<BluetoothMouseDirection>())
        foreach (var reverseX in new[] { false, true })
        foreach (var reverseY in new[] { false, true })
        foreach (var dpi in new[] { 1d, 1.25, 1.5, 2 })
        {
            var surface = new MappingPreviewSurface(0, 0, "test", 1, dimensions.Item1, dimensions.Item2,
                rotation, direction, direction, reverseX, reverseY);
            var point = PreviewCoordinateMapper.Project(.23, .71, 800 * dpi, 600 * dpi, surface.Width, surface.Height);
            var normalized = PreviewCoordinateMapper.Normalize(point.X, point.Y, 800 * dpi, 600 * dpi, surface.Width, surface.Height)!.Value;
            var device = surface.ToDevice(normalized.X, normalized.Y);
            var preview = surface.ToPreview(device.X, device.Y);
            MappingAssert(Math.Abs(preview.X - .23) < 1e-10 && Math.Abs(preview.Y - .71) < 1e-10,
                "Mouse/pick/marker roundtrip drifted with rotation, resolution or DPI.");
        }
        foreach (var action in Enum.GetValues<MappedTouchAction>().Where(a => a is >= MappedTouchAction.SwipeUp and <= MappedTouchAction.SwipeRight))
        {
            var constrained = KeyboardMappingOverlayWindow.ConstrainEnd(action, (.5, .5), (.2, .8));
            MappingAssert(action switch {
                MappedTouchAction.SwipeUp => constrained == (.5, .5),
                MappedTouchAction.SwipeDown => constrained == (.5, .8),
                MappedTouchAction.SwipeLeft => constrained == (.2, .5),
                _ => constrained == (.5, .5), }, "Directional picking reversed the selected gesture.");
        }
        Console.WriteLine("PASS shared letterbox rejection, content coordinates, iPhone/iPad portrait/landscape, four rotations, direction/reversal, 100/125/150/200% scaling.");
        foreach (var dpi in new[] { 1d, 1.25, 1.5, 2 })
        foreach (var (preview, picture, area) in new[] {
            (new Rect(100,100,1000,600), new Rect(450,100,300,600), new Rect(0,0,1920,1080)),
            (new Rect(100,100,600,900), new Rect(100,400,600,300), new Rect(0,0,1920,1080)),
            (new Rect(500,100,300,650), new Rect(500,100,300,650), new Rect(0,0,1920,1080)),
            (new Rect(-1500,100,800,700), new Rect(-1200,100,200,700), new Rect(-1920,0,1920,1080)) })
        {
            Rect Scale(Rect value) => new(value.X * dpi, value.Y * dpi, value.Width * dpi, value.Height * dpi);
            var placement = PreviewCoordinateMapper.PlaceOverlayToolbar(Scale(preview), Scale(picture), Scale(area),
                new Size(200 * dpi, 40 * dpi), 8 * dpi);
            MappingAssert(!placement.IntersectsWith(Scale(picture)) && Scale(area).Contains(placement),
                "The picking toolbar covers the picture or escapes its monitor at different DPI/origins.");
        }
        var full = new Rect(0, 0, 1920, 1080);
        MappingAssert(full.Contains(PreviewCoordinateMapper.PlaceOverlayToolbar(full, full, full, new Size(200, 40), 8)),
            "Fullscreen fallback left its visible display.");
        Console.WriteLine("PASS picking hint placement: side/top bars, outside narrow preview, negative monitor origin and 100/125/150/200% DPI.");
    }

    private static void TestMappingOverlayInteraction(App app, string output)
    {
        var owner = new Window { Width = 820, Height = 680, Content = new Border { Background = Brushes.Black }, ShowInTaskbar = false };
        app.MainWindow = owner;
        owner.Show();
        var handle = new WindowInteropHelper(owner).Handle;
        var surface = new MappingPreviewSurface(handle, handle, "overlay-test", 1, 1000, 2000, 0,
            BluetoothMouseDirection.Up, BluetoothMouseDirection.Right, false, false);
        var overlay = new KeyboardMappingOverlayWindow(surface);
        var inputTrace = new List<string>();
        overlay.MouseLeftButtonDown += (_, _) => inputTrace.Add("down");
        overlay.MouseLeftButtonUp += (_, _) => inputTrace.Add("up");
        overlay.GotMouseCapture += (_, _) => inputTrace.Add("capture");
        overlay.LostMouseCapture += (_, _) => inputTrace.Add("lost");
        overlay.Deactivated += (_, _) => inputTrace.Add("deactivated");
        var entry = MappingEntry() with { DeviceCoordinates = true, X = .23, Y = .71 };
        try
        {
            overlay.Update(surface, [entry]);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(150));
            var hwnd = new WindowInteropHelper(overlay).Handle;
            MappingAssert(!overlay.IsHitTestVisible && (MappingGetStyle(hwnd, -20).ToInt64() & 0x08000020) == 0x08000020,
                "Normal overlay can intercept clicks or activation.");
            MappingAssert(MappingSendMessage(hwnd, 0x84, 0, 0) == -1, "Normal overlay does not return HTTRANSPARENT.");
            SaveWindowRender(overlay, Path.Combine(output, "overlay-persistent.png"));
            var pixels = MappingOverlayPixelCount(overlay);
            MappingAssert(pixels > 20, "Enabled mapping marker was not rendered.");
            overlay.Update(surface, [entry with { Enabled = false }]);
            MappingAssert(MappingOverlayPixelCount(overlay) == 0, "Disabled mapping left visible pixels.");
            overlay.Update(surface, []);
            MappingAssert(MappingOverlayPixelCount(overlay) == 0, "Deleted mapping left visible pixels.");
            overlay.Update(surface, [entry]);
            MappingAssert(MappingOverlayPixelCount(overlay) > 20, "Re-enabled mapping did not render immediately.");
            owner.Width = 1100; owner.Height = 800;
            owner.UpdateLayout(); AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            overlay.Update(surface, [entry]);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            MappingAssert(overlay.ActualWidth > 1000, "Overlay failed to follow owner client resize.");
            KeyboardMappingEntry? picked = null;
            var completions = 0;
            ActivateMappingTestWindow(owner);
            overlay.BeginPick(new(entry, surface, result => { picked = result; ++completions; }));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            MappingAssert(overlay.IsPicking && overlay.IsHitTestVisible, "Picking did not enable input.");
            SaveWindowRender(overlay, Path.Combine(output, "overlay-picking.png"));
            var pickingToolbar = (Window)KeyboardField(overlay, "_pickingToolbar");
            var toolbarBounds = (Rect)KeyboardField(overlay, "_toolbarScreenBounds");
            var videoBounds = PreviewCoordinateMapper.ContentRect((int)KeyboardField(overlay, "_pixelWidth"),
                (int)KeyboardField(overlay, "_pixelHeight"), surface.Width, surface.Height);
            var nativeOrigin = overlay.PointToScreen(new Point()); videoBounds.Offset(nativeOrigin.X, nativeOrigin.Y);
            MappingAssert(!toolbarBounds.IntersectsWith(videoBounds), "The picking hint covers the video instead of its black bars.");
            MappingAssert(pickingToolbar.ActualHeight < 50 && pickingToolbar.ActualWidth < 500,
                $"The single-row picking hint is oversized: {pickingToolbar.ActualWidth}x{pickingToolbar.ActualHeight}.");
            var hintOrigin = pickingToolbar.PointToScreen(new Point());
            var hintEnd = pickingToolbar.PointToScreen(new Point(pickingToolbar.ActualWidth, pickingToolbar.ActualHeight));
            MappingAssert((hintOrigin - toolbarBounds.TopLeft).Length < 2 && (hintEnd - toolbarBounds.BottomRight).Length < 3,
                $"The actual hint window differs from its clear-of-video placement: actual={hintOrigin}..{hintEnd}, requested={toolbarBounds}.");
            MappingAssert(MappingSendMessage(new WindowInteropHelper(pickingToolbar).Handle, 0x21, 0, 0) == 3 &&
                MappingGetForeground() == hwnd, "Showing or clicking the hint steals the picking window's activation.");
            SaveWindowRender(pickingToolbar, Path.Combine(output, "picking-toolbar.png"));
            ActivateMappingTestWindow(owner);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            MappingAssert(overlay.IsPicking && completions == 0,
                "The preview reclaiming activation cancelled the in-progress pick.");
            ActivateMappingTestWindow(overlay);
            // Real native mouse messages enter WPF's input pipeline. Coordinates
            // stay below the small toolbar and inside the known video rectangle.
            var x = (int)(overlay.ActualWidth * .5);
            var y = (int)(overlay.ActualHeight * .6);
            var screen = overlay.PointToScreen(new Point(x, y));
            var origin = overlay.PointToScreen(new Point());
            var px = (int)(screen.X - origin.X); var py = (int)(screen.Y - origin.Y);
            MappingSetCursorPos((int)screen.X, (int)screen.Y);
            MappingSendMessage(hwnd, 0x200, 0, (nint)((py << 16) | px));
            DrainDispatcher();
            MappingSendMessage(hwnd, 0x201, 1, (nint)((py << 16) | px));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingSendMessage(hwnd, 0x202, 0, (nint)((py << 16) | px));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingAssert(completions == 1 && picked is { DeviceCoordinates: true } && !overlay.IsPicking,
                $"Native click did not complete and exit visual picking: completions={completions}, picking={overlay.IsPicking}, result={picked}, foreground={MappingGetForeground()}, overlay={hwnd}, trace={string.Join(',', inputTrace)}.");
            MappingAssert(Math.Abs(picked!.X - .5) < .01 && Math.Abs(picked.Y - .6) < .01,
                $"Visual click position differs from the shared mouse coordinates: {picked.X}, {picked.Y}.");
            // A zero-distance drag must leave the picker ready to retry and explain why.
            overlay.BeginPick(new(entry with { Action = MappedTouchAction.SwipeLeft }, surface, result => picked = result));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
            var samePoint = (nint)((py << 16) | px);
            MappingSendMessage(hwnd, 0x200, 0, samePoint);
            DrainDispatcher();
            MappingSendMessage(hwnd, 0x201, 1, samePoint);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingSendMessage(hwnd, 0x202, 0, samePoint);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(70));
            var hint = (TextBlock)KeyboardField(overlay, "_hint");
            MappingAssert(overlay.IsPicking && !overlay.IsMouseCaptured &&
                hint.Text.Contains(LocalizationService.Get("MappingDragAgain")) &&
                hint.Text.Contains(LocalizationService.Get("MappingActionSwipeLeft")), "Missing swipe correction hint");
            SaveWindowRender(pickingToolbar, Path.Combine(output, "retry-hint.png"));
            overlay.CancelPick();
            foreach (var action in Enum.GetValues<MappedTouchAction>())
            {
                inputTrace.Clear();
                var current = entry with { Action = action };
                overlay.BeginPick(new(current, surface, result => picked = result));
                AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                var end = action switch
                {
                    MappedTouchAction.SwipeUp => (.5, .35), MappedTouchAction.SwipeDown => (.5, .8),
                    MappedTouchAction.SwipeLeft => (.3, .6), MappedTouchAction.SwipeRight => (.7, .6),
                    MappedTouchAction.Swipe => (.7, .35), _ => (.5, .6),
                };
                void Pointer(int message, double nx, double ny)
                {
                    var point = PreviewCoordinateMapper.Project(nx, ny, (int)KeyboardField(overlay, "_pixelWidth"),
                        (int)KeyboardField(overlay, "_pixelHeight"), surface.Width, surface.Height);
                    var basePoint = overlay.PointToScreen(new Point());
                    var target = new MappingInputPoint((int)(basePoint.X + point.X), (int)(basePoint.Y + point.Y));
                    MappingSetCursorPos(target.X, target.Y);
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
                    if (message == 0x201)
                    {
                        MappingAssert(MappingWindowFromPoint(target) == hwnd, "The test target is covered by another window.");
                        MappingMouseEvent(2, 0, 0, 0, 0);
                    }
                    if (message == 0x202) MappingMouseEvent(4, 0, 0, 0, 0);
                }
                // BeginPick changes a click-through HWND into an input surface.
                // Deliver the move/enter transition before the button event,
                // as the normal Windows mouse queue does after moving here.
                Pointer(0x200, .5, .6);
                DrainDispatcher();
                Pointer(0x201, .5, .6);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                Pointer(0x200, end.Item1, end.Item2);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
                Pointer(0x202, end.Item1, end.Item2);
                // Native input is queued separately. Wait for the up event to finish
                // the pick even when a loaded dispatcher takes more than one frame.
                var deadline = Environment.TickCount64 + 1000;
                do { AdvanceDispatcher(TimeSpan.FromMilliseconds(30)); }
                while (overlay.IsPicking && Environment.TickCount64 < deadline);
                MappingAssert(!overlay.IsPicking && picked is not null && picked.Action == action && picked.Validate() is null,
                    $"{action} native picking did not finish with a valid mapping: picking={overlay.IsPicking}, result={picked?.Action}, error={picked?.Validate()}, foreground={MappingGetForeground()}, overlay={hwnd}, trace={string.Join(',', inputTrace)}.");
                if (current.IsSwipe)
                    MappingAssert(Math.Abs(picked!.EndX - end.Item1) < .01 && Math.Abs(picked.EndY - end.Item2) < .01 &&
                        picked.DurationMs >= 80, $"{action} picking lost drag endpoint or measured duration. Expected {end}, received {picked.EndX}, {picked.EndY}, {picked.DurationMs}ms.");
            }
            // The old panel covered the top of a portrait phone. Pick there
            // using the same native input route as ordinary point selection.
            overlay.BeginPick(new(entry, surface, result => picked = result));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            var topTarget = (Point)KeyboardCall(overlay, "Project", .5d, .02d)!;
            var topScreen = overlay.PointToScreen(topTarget);
            var baseScreen = overlay.PointToScreen(new Point());
            var topX = (int)(topScreen.X - baseScreen.X); var topY = (int)(topScreen.Y - baseScreen.Y);
            MappingSetCursorPos((int)topScreen.X, (int)topScreen.Y);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingAssert(MappingWindowFromPoint(new((int)topScreen.X, (int)topScreen.Y)) == hwnd,
                "The top-of-picture test target is covered by another window.");
            MappingMouseEvent(2, 0, 0, 0, 0); AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingMouseEvent(4, 0, 0, 0, 0); AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            MappingAssert(!overlay.IsPicking && picked is not null && Math.Abs(picked.Y - .02) < .01,
                $"The former hint location still blocks selecting the top of the picture: picking={overlay.IsPicking}, point={picked?.X:F3},{picked?.Y:F3}, target={topTarget}, native={topX},{topY}, foreground={MappingGetForeground()}, overlay={hwnd}.");
            overlay.BeginPick(new(entry with { Action = MappedTouchAction.Swipe }, surface, result => picked = result));
            var retry = (Button)KeyboardField(overlay, "_retry");
            SetKeyboardField(overlay, "_start", ((double, double)?)(.2, .3));
            void ClickHintButton(Button button)
            {
                AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                var target = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                MappingSetCursorPos((int)target.X, (int)target.Y);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(40));
                MappingAssert(MappingWindowFromPoint(new((int)target.X, (int)target.Y)) == new WindowInteropHelper(pickingToolbar).Handle,
                    "The hint button is covered by another window.");
                MappingMouseEvent(2, 0, 0, 0, 0); AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
                MappingMouseEvent(4, 0, 0, 0, 0); AdvanceDispatcher(TimeSpan.FromMilliseconds(60));
            }
            ClickHintButton(retry);
            MappingAssert(overlay.IsPicking && KeyboardField(overlay, "_start") is null,
                "Retry cancelled the picker or retained the previous drag start.");
            MappingAssert(MappingGetForeground() == hwnd, "The hint button stole activation from the picker.");
            var hintRow = (StackPanel)((Border)KeyboardField(overlay, "_toolbar")).Child;
            ClickHintButton(hintRow.Children.OfType<Button>().Last());
            MappingAssert(!overlay.IsPicking && picked is null && !pickingToolbar.IsVisible,
                "Cancel left the picker or its hint window visible.");
            var exclusion = new Rect(nativeOrigin.X + 100, nativeOrigin.Y + 100, 200, 40);
            SetKeyboardField(overlay, "_toolbarOverVideo", true);
            SetKeyboardField(overlay, "_toolbarScreenBounds", exclusion);
            KeyboardCall(overlay, "UpdatePickingToolbarOcclusion", overlay.PointFromScreen(exclusion.TopLeft + new Vector(30, 20)));
            MappingAssert(pickingToolbar.Opacity == 0 && !pickingToolbar.IsHitTestVisible,
                "The fullscreen hint does not get out of the picking pointer's way.");
            KeyboardCall(overlay, "UpdatePickingToolbarOcclusion", new Point(0, 0));
            MappingAssert(pickingToolbar.Opacity == 1 && pickingToolbar.IsHitTestVisible,
                "The fullscreen hint does not return after the pointer leaves it.");
            // The fallback over a full-screen image must never swallow a
            // target, including a pointer that jumps directly onto the hint.
            KeyboardCall(pickingToolbar, "SetClickThrough", true);
            MappingAssert(MappingSendMessage(new WindowInteropHelper(pickingToolbar).Handle, 0x84, 0, 0) == -1 &&
                (MappingGetStyle(new WindowInteropHelper(pickingToolbar).Handle, -20).ToInt64() & 0x20) != 0,
                "Fullscreen fallback can intercept a click intended for the video.");
            foreach (var language in new[] { "zh-CN", "zh-TW", "zh-HK", "en-US", "ja-JP" })
            {
                LocalizationService.SetLanguage(language);
                overlay.BeginPick(new(entry with { Action = MappedTouchAction.Swipe }, surface, _ => { }));
                AdvanceDispatcher(TimeSpan.FromMilliseconds(20));
                MappingAssert(pickingToolbar.ActualHeight < 50 && ReferenceEquals(pickingToolbar, KeyboardField(overlay, "_pickingToolbar")),
                    "Picking rebuilt its hint window or wrapped it to multiple rows.");
                SaveWindowRender(pickingToolbar, Path.Combine(output, "toolbar-" + language + ".png"));
                overlay.CancelPick();
            }
            LocalizationService.SetLanguage("zh-CN");
            overlay.BeginPick(new(entry, surface, result => { picked = result; ++completions; }));
            pickingToolbar.Close();
            overlay.Update(surface, [entry]);
            MappingAssert(overlay.IsPicking && KeyboardField(overlay, "_pickingToolbar") is Window replacement &&
                replacement.IsVisible && !ReferenceEquals(replacement, pickingToolbar),
                "A closed toolbar must be recreated without ending the active pick.");
            overlay.Update(surface with { Rotation = 1 }, [entry]);
            MappingAssert(completions == 2 && picked is null && !overlay.IsPicking, "Rotation left an invalid pick active.");
            overlay.BeginPick(new(entry, surface with { Rotation = 1 }, result => { picked = result; ++completions; }));
            owner.Hide(); overlay.Update(surface with { Rotation = 1 }, []);
            MappingAssert(completions == 3 && !overlay.IsVisible, "Hidden/disconnected surface retained a ghost picker.");
            MappingAssert(KeyboardField(overlay, "_pickingToolbar") is not Window remaining || !remaining.IsVisible,
                "Hiding the owner left its picking hint behind.");
            Console.WriteLine("PASS real owned HWND overlay, rendered enabled/disabled/deleted markers, click-through, resize, native click and all eight action picks, timed drag, automatic exit, rotation cancellation and hidden-owner cleanup.");
        }
        finally { MappingMouseEvent(4, 0, 0, 0, 0); overlay.Close(); owner.Close(); }
    }

    private static int MappingOverlayPixelCount(Window window)
    {
        window.UpdateLayout();
        var width = Math.Max(1, (int)window.ActualWidth); var height = Math.Max(1, (int)window.ActualHeight);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var data = new byte[width * height * 4];
        bitmap.CopyPixels(data, width * 4, 0);
        var count = 0;
        for (var i = 3; i < data.Length; i += 4) if (data[i] > 5) ++count;
        return count;
    }

    private static void TestMappingSurfaceLifecycle(App app)
    {
        var snapshot = app.UpdateSettings.Clone();
        var main = CreateWorkspaceTestWindow(app);
        var vm = (ViewModels.MainViewModel)KeyboardField(main, "_viewModel");
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        var previews = (MultiDevicePreviewManager)KeyboardField(main, "_secondaryMirrors");
        var windows = (Dictionary<string, NativePreviewWindow>)KeyboardField(previews, "_windows");
        var overlays = (Dictionary<nint, KeyboardMappingOverlayWindow>)KeyboardField(main, "_mappingOverlays");
        var host = (Controls.NativePreviewHost)main.FindName("MainPreviewHost");
        var constructor = typeof(Models.DeviceViewModel).GetConstructors(KeyboardTestMembers).Single();
        Models.DeviceViewModel Device(string id, string model) => (Models.DeviceViewModel)constructor.Invoke([
            id, id, model, "18", "USB", "", Enum.Parse(constructor.GetParameters()[6].ParameterType, "Ready")]);
        var phone = Device("mapping-lifecycle-phone", "iPhone15,2");
        var pad = Device("mapping-lifecycle-pad", "iPad14,3");
        using var phoneHandle = new Interop.NativeSessionHandle(123, ownsHandle: false);
        using var padHandle = new Interop.NativeSessionHandle(124, ownsHandle: false);
        var phoneSession = new Models.DeviceCaptureState { Udid = phone.Udid, Handle = phoneHandle };
        var padSession = new Models.DeviceCaptureState { Udid = pad.Udid, Handle = padHandle };
        NativePreviewWindow Shell(string title, uint width, uint height)
        {
            var ctor = typeof(NativePreviewWindow).GetConstructors(KeyboardTestMembers).Single();
            var values = ctor.GetParameters().Select(p => p.DefaultValue).ToArray();
            object[] required = [width, height, title, (Func<nint, bool>)(_ => true),
                (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
            Array.Copy(required, values, required.Length);
            var shell = (NativePreviewWindow)ctor.Invoke(values);
            KeyboardCall(shell, "ShowInitially");
            return shell;
        }
        NativePreviewWindow? first = null, second = null;
        try
        {
            SetKeyboardField(vm, "_selectedDevice", phone);
            SetKeyboardField(vm, "_isCapturing", true);
            SetKeyboardField(vm, "_sourceVideoWidth", 1170u); SetKeyboardField(vm, "_sourceVideoHeight", 2532u);
            host.Visibility = Visibility.Visible; host.Width = 500; host.Height = 600;
            main.UpdateLayout(); host.SetPresentationVisible(true);
            sessions.Set(phoneSession); sessions.Set(padSession);
            var settings = new KeyboardMappingSettings { Enabled = true, Mappings = [MappingEntry() with { DeviceCoordinates = true }] };
            MappingAssert(KeyboardCall(main, "ApplyKeyboardMapping", settings) is null, "Could not enable mappings.");
            MappingAssert(overlays.Count == 1 && overlays.Values.Single().Surface.Window == host.WindowHandle,
                "Main native preview did not receive its persistent overlay.");
            first = Shell("Mapping phone preview test", 1170, 2532);
            MappingAssert(IsTouchWindow(first.Handle, out _), "Independent preview did not register native touch input.");
            second = Shell("Mapping iPad preview test", 1668, 2388);
            windows.Add(phone.Udid, first); windows.Add(pad.Udid, second);
            KeyboardCall(main, "RefreshMappingOverlays");
            MappingAssert(overlays.Count == 2 && overlays.ContainsKey(first.Handle) && !overlays.ContainsKey(second.Handle),
                "Current-device overlays leaked onto an unrelated independent preview.");
            settings.Mappings[0] = settings.Mappings[0] with { Enabled = false };
            KeyboardCall(main, "ApplyKeyboardMapping", settings);
            var router = (KeyboardInputRouter)KeyboardField(main, "_keyboardRouter");
            MappingAssert(overlays.Count == 0 && router.RequestedMode == KeyboardInputMode.Direct,
                "Disabling the last active row must release mapping ownership and remove both overlays.");
            settings.Mappings[0] = settings.Mappings[0] with { Enabled = true, X = .72, Y = .37 };
            KeyboardCall(main, "ApplyKeyboardMapping", settings);
            MappingAssert(overlays.Values.All(o => MappingOverlayPixelCount(o) > 0), "Editing/re-enabling failed to redraw both previews.");
            first.ToggleFullScreen(); KeyboardCall(main, "RefreshMappingOverlays");
            MappingAssert(overlays[first.Handle].IsVisible, "Fullscreen lost the independent overlay.");
            first.ToggleFullScreen();
            SetKeyboardField(vm, "_selectedDevice", pad);
            SetKeyboardField(vm, "_sourceVideoWidth", 1668u); SetKeyboardField(vm, "_sourceVideoHeight", 2388u);
            KeyboardCall(main, "OnMappingContextChanged", nameof(ViewModels.MainViewModel.SelectedDevice));
            MappingAssert(overlays.Count == 2 && !overlays.ContainsKey(first.Handle) && overlays.ContainsKey(second.Handle) &&
                overlays.Values.All(o => o.Surface.Device == pad.Udid && o.Surface.Width == 1668),
                "Switching devices retained the phone's window or resolution.");
            second.SetSourceDimensions(2388, 1668);
            SetKeyboardField(vm, "_sourceVideoWidth", 2388u); SetKeyboardField(vm, "_sourceVideoHeight", 1668u);
            KeyboardCall(main, "RefreshMappingOverlays");
            MappingAssert(overlays.Values.All(o => o.Surface.Width == 2388 && o.Surface.Height == 1668), "Landscape left stale geometry.");
            sessions.Remove(pad.Udid); KeyboardCall(main, "RefreshMappingOverlays");
            MappingAssert(overlays.Count == 0, "Disconnect left ghost overlays despite a missing current session.");
            sessions.Set(padSession); KeyboardCall(main, "RefreshMappingOverlays");
            MappingAssert(overlays.Count == 2, "Reconnect failed to restore current-device overlays.");
            settings.Mappings.Clear(); KeyboardCall(main, "ApplyKeyboardMapping", settings);
            MappingAssert(overlays.Count == 0 && router.RequestedMode == KeyboardInputMode.Direct &&
                settings.Enabled, "Deleting the last row must restore direct ownership with mapping still enabled.");
            ActivateMappingTestWindow(main);
            KeyboardCall(main, "SetSettingsPanelVisible", true);
            FinishWorkspaceReveal(main);
            var cancelled = 0;
            Action<KeyboardMappingEntry?> finish = result => { if (result is null) cancelled++; };
            MappingAssert(KeyboardCall(main, "BeginMappingPositionPick", MappingEntry(), finish) is null,
                "Selecting a position requires an already visible preview.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(350));
            MappingAssert((bool)KeyboardField(main, "_isSettingsPanelVisible") &&
                overlays.TryGetValue(second.Handle, out var picker) && picker.IsPicking && cancelled == 0,
                "Entering the picker while editing settings disturbed the preview layout or ended the pick.");
            KeyboardCall(main, "CancelMappingPositionPick");
            MappingAssert(cancelled == 1 && overlays.Count == 0 && (bool)KeyboardField(main, "_isSettingsPanelVisible"),
                "Cancel must return to the same settings layout and release the temporary overlay.");
            settings.Enabled = false; KeyboardCall(main, "ApplyKeyboardMapping", settings);
            MappingAssert(overlays.Count == 0, "Turning mappings off retained overlays.");
            vm.ManageKeyboardMappingCommand.Execute(null);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(320));
            var manager = (KeyboardMappingWindow)KeyboardField(main, "_mappingWindow");
            MappingAssert(manager.ProfilePage.IsVisible && !manager.IsEditing, "Profile library captured the preview.");
            manager.AddProfileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(280));
            var panel = (MarkerPanel)manager.MarkerHost.Content;
            var canvas = (MappingCanvas)KeyboardField(panel, "_overlay");
            var live = (CanvasWindow)KeyboardField(panel, "_live");
            MappingAssert(manager.IsDocked && live.IsVisible && canvas.CurrentBounds is { Width: > 0 } &&
                panel.Surface?.Window == host.WindowHandle && !(main.FindName("MappingPractice") as Border)!.IsVisible,
                "Main renderer must edit in place and keep the practice canvas hidden.");
            ActivateMappingTestWindow(live);
            var position = new Point(canvas.ActualWidth * .4, canvas.ActualHeight * .6);
            manager.OptionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(manager.PickLeftButton.IsVisible && !panel.KeysPage.IsVisible, "Mouse mapping must stay on the options page.");
            manager.PickLeftButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(canvas.Picking, "The docked mouse picker did not capture the preview.");
            canvas.PointerDown(position, 100);
            canvas.PointerUp(position, 210);
            MappingAssert(!canvas.Picking && manager.CurrentMapping.Game.LeftButton is not null &&
                manager.CurrentMapping.Game.RightButton is null && manager.ClearLeftButton.IsEnabled &&
                canvas.Markers.Count == 0, "Picking a mouse target must not create a keyboard marker.");
            manager.ClearLeftButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(manager.CurrentMapping.Game.LeftButton is null, "Docked clear did not persist.");
            manager.BackToKeys.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ActivateMappingTestWindow(live);
            canvas.PointerDown(position, 100);
            canvas.PointerUp(position, 210);
            ActivateMappingTestWindow(main);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(90));
            MappingAssert(panel.GuideButton.IsVisible && panel.NewKeyField.IsVisible && !panel.IsRecording &&
                !((KeyboardMappingCapture)KeyboardField(main, "_mappingCapture")).Waiting,
                "Returning to the sidebar lost the point or captured keys before focus.");
            panel.GuideButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(canvas.Markers.Count == 1 && !canvas.Markers[0].Linked && !panel.Pending.IsVisible &&
                !((KeyboardMappingCapture)KeyboardField(main, "_mappingCapture")).Waiting, "A guide retained key capture.");
            canvas.Undo();
            MappingAssert(canvas.Markers.Count == 0, "Undo did not release a visual guide.");
            var priorWidth = canvas.CurrentBounds!.Value.Width;
            host.Width = 380;
            var resizeDeadline = Environment.TickCount64 + 1500;
            do { AdvanceDispatcher(TimeSpan.FromMilliseconds(45)); }
            while ((canvas.CurrentBounds is not { } resized || resized.Width >= priorWidth) && Environment.TickCount64 < resizeDeadline);
            MappingAssert(canvas.CurrentBounds is { } area && area.Width < priorWidth,
                $"The editing layer did not follow native resize. Before={priorWidth}, after={canvas.CurrentBounds?.Width}, host={host.ActualWidth}.");
            KeyboardCall(main, "SetSettingsPanelVisible", false);
            FinishWorkspaceReveal(main);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(140));
            MappingAssert(!live.IsVisible && !manager.IsEditing, "Closing settings left the native input layer active.");
            KeyboardCall(main, "SetSettingsPanelVisible", true);
            FinishWorkspaceReveal(main);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(160));
            MappingAssert(live.IsVisible && manager.IsEditing, "Reopening the settings panel did not restore the editor.");
            manager.DoneButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            MappingAssert(!live.IsVisible && !canvas.IsVisible && main.ControlPanelContent.IsVisible,
                "Finishing did not restore native preview interaction and settings.");
            var labels = new ProfileLibrary();
            labels.Add(new GameProfile { Name = "Guide", UseMarkerStyles = true, ShowMarkers = true,
                Markers = [new Marker { Label = "Guide", XRatio = .4f, YRatio = .4f }] });
            settings.ProfileLibrary = ProfileStore.Snapshot(labels);
            var previousMode = router.RequestedMode;
            KeyboardCall(main, "SaveMarkerStyles", settings);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(160));
            MappingAssert(overlays.Count != 0 && MappingOverlayPixelCount(overlays[host.WindowHandle]) > 0 &&
                router.RequestedMode == previousMode && !settings.Enabled, "Visual guides must work independently of input.");
            labels.Current.ShowMarkers = false;
            settings.ProfileLibrary = ProfileStore.Snapshot(labels);
            KeyboardCall(main, "SaveMarkerStyles", settings);
            MappingAssert(overlays.Count == 0, "Hidden guides left the native overlay behind.");
            Console.WriteLine("PASS docked editing over a real native preview, resize, hide, reopen, passive guides and cleanup.");
            Console.WriteLine("PASS actual main HwndHost and independent native preview shells, immediate edits/toggles, fullscreen, multi-device selection, orientation, disconnect/reconnect and global-off cleanup (inert renderer/session fixtures).");
        }
        finally
        {
            windows.Clear(); first?.Dispose(); second?.Dispose();
            sessions.Remove(phone.Udid); sessions.Remove(pad.Udid);
            SetKeyboardField(vm, "_isCapturing", false);
            // This fixture creates a real main D3D renderer. CloseWorkspaceTestWindow
            // deliberately bypasses asynchronous app shutdown; release its core
            // here so process teardown cannot strand a live graphics worker.
            AwaitMapping(vm.ShutdownAsync());
            CloseWorkspaceTestWindow(main); app.RestoreUpdateSettings(snapshot);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint MappingGetStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint MappingSendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] private static extern bool MappingSetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct MappingInputPoint(int X, int Y);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")] private static extern nint MappingWindowFromPoint(MappingInputPoint point);
    [DllImport("user32.dll", EntryPoint = "mouse_event")] private static extern void MappingMouseEvent(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll", EntryPoint = "SetFocus")] private static extern nint MappingSetFocus(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")] private static extern bool MappingSetForeground(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint MappingWindowThread(nint hwnd, out uint process);
    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")] private static extern uint MappingCurrentThread();
    [DllImport("user32.dll", EntryPoint = "AttachThreadInput")] private static extern bool MappingAttachInput(uint source, uint target, bool attach);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern nint MappingGetForeground();
    [DllImport("user32.dll", EntryPoint = "IsWindowEnabled")] private static extern bool MappingIsEnabled(nint hwnd);
}
