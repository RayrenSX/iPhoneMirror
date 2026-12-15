using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestUnifiedKeyboardDispatch(bool recoveryOnly = false)
    {
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, IsUiPreviewMode = true };
        app.InitializeComponent();
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var hookProc = (Delegate)KeyboardField(main, "_keyboardHookProc");
        SetKeyboardField(main, "_keyboardHookProc", Delegate.CreateDelegate(hookProc.GetType(),
            typeof(Program).GetMethod(nameof(RecoveryTestHook), System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!));
        // This fixture supplies the foreground HWND and invokes the real
        // handlers itself. Desktop activation while the dispatcher pumps can
        // otherwise race the synthetic focus-away assertion.
        var activated = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), main,
            typeof(MainWindow).GetMethod("OnMainKeyboardActivated", KeyboardTestMembers)!);
        var deactivated = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), main,
            typeof(MainWindow).GetMethod("OnMainKeyboardDeactivated", KeyboardTestMembers)!);
        var keyboardFocus = (System.Windows.Input.KeyboardFocusChangedEventHandler)Delegate.CreateDelegate(
            typeof(System.Windows.Input.KeyboardFocusChangedEventHandler), main,
            typeof(MainWindow).GetMethod("OnMainKeyboardFocusChanged", KeyboardTestMembers)!);
        main.Activated -= activated;
        main.Deactivated -= deactivated;
        main.PreviewGotKeyboardFocus -= keyboardFocus;
        var vm = (MainViewModel)KeyboardField(main, "_viewModel");
        var hwnd = new WindowInteropHelper(main).Handle;
        nint foreground = hwnd;
        SetKeyboardField(main, "_keyboardForegroundWindow", (Func<nint>)(() => foreground));
        SetKeyboardField(main, "_keyboardFocusedWindow", (Func<nint>)(() => (nint)123));
        SetKeyboardField(main, "_isPhysicalKeyboardKeyDown", (Func<int, bool>)(_ => false));
        var preview = (NativePreviewHost)main.FindName("MainPreviewHost");
        SetKeyboardField(preview, "_window", (nint)123);
        var ctor = typeof(DeviceViewModel).GetConstructors(KeyboardTestMembers).Single();
        var phone = (DeviceViewModel)ctor.Invoke(["router-phone", "Router fixture", "iPhone15,2", "18.0", "USB", "",
            Enum.Parse(ctor.GetParameters()[6].ParameterType, "Ready")]);
        SetKeyboardField(vm, "_selectedDevice", phone);
        SetKeyboardField(vm, "_isCapturing", true);
        SetKeyboardField(vm, "_sourceVideoWidth", 390u); SetKeyboardField(vm, "_sourceVideoHeight", 844u);
        var sessions = (DeviceSessionManager)KeyboardField(vm, "_sessions");
        sessions.Set(new() { Udid = phone.Udid, Handle = new NativeSessionHandle(456, ownsHandle: false) });
        using var packets = new MemoryStream();
        using var writer = new StreamWriter(packets, leaveOpen: true);
        var host = new UsbTouchBridgeHost();
        var bridge = (DirectUsbInputBridge)KeyboardField(host, "_bridge");
        SetKeyboardField(bridge, "_stdin", writer); SetKeyboardField(bridge, "<IsReady>k__BackingField", true);
        SetKeyboardField(host, "<State>k__BackingField", ReverseControlState.Ready);
        var controls = (IDictionary)KeyboardField(vm, "_deviceControls");
        var control = new DeviceControlSession(phone.Udid) { AppleUdid = phone.Udid, WiredBridge = host,
            WirelessBridge = host, WiredConnected = true, WirelessConnected = true };
        controls[phone.Udid] = control;
        var router = (KeyboardInputRouter)KeyboardField(main, "_keyboardRouter");
        var settings = new KeyboardMappingSettings { Enabled = true, SuppressOriginalKey = true,
            Mappings = new[] { 0x57, 0x41, 0x53, 0x44, 0x43, 0x56 }.Select(vk => new KeyboardMappingEntry
                { Key = new(vk, 0, false), Action = MappedTouchAction.HoldUntilRelease, DeviceCoordinates = true }).ToList() };
        var shortcuts = Enum.GetValues<BluetoothShortcutAction>().ToDictionary(a => a, _ => KeyboardShortcut.Unbound);
        shortcuts[BluetoothShortcutAction.Home] = new(KeyboardShortcut.Control, 0x53);
        var stored = (Dictionary<BluetoothShortcutAction, KeyboardShortcut>)KeyboardField(main, "_bluetoothShortcuts");
        foreach (var binding in shortcuts) stored[binding.Key] = binding.Value;
        KeyboardCall(main, "ConfigureKeyboardShortcuts", shortcuts);
        // Actual unmanaged hook callback, with non-injected test packets. No
        // global SendInput and no real phone: only the bridge writer is replaced.
        var data = Marshal.AllocHGlobal(24);
        void Key(int vk, bool down) => PhysicalKey(vk, 0, down);
        void PhysicalKey(int vk, int scan, bool down, bool extended = false)
        {
            for (var offset = 0; offset < 24; offset += 4) Marshal.WriteInt32(data, offset, 0);
            Marshal.WriteInt32(data, 0, vk);
            Marshal.WriteInt32(data, 4, scan);
            Marshal.WriteInt32(data, 8, extended ? 1 : 0);
            KeyboardCall(main, "KeyboardHookProcedure", 0, down ? (nint)0x100 : (nint)0x101, data);
        }
        void SetMapping(bool enabled)
        {
            settings.Enabled = enabled; SetKeyboardField(main, "_mappingSettings", settings);
            KeyboardCall(main, enabled ? "TryEnterKeyboardMappingInputMode" : "LeaveKeyboardMappingInputMode");
            AwaitMapping((Task)KeyboardField(main, "_keyboardHandoff")); ReleaseTestPhysicalKeys(main);
        }
        void Finish()
        {
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            DrainShortcutQueue(main);
        }
        void FinishClipboard()
        {
            Finish();
            AwaitMapping(Task.WhenAll((HashSet<Task>)KeyboardField(main, "_keyboardSends")));
            Finish();
        }
        const string clipboardText = "中文 / café / 😀";
        SetKeyboardField(main, "_readClipboardText", (Func<string>)(() => clipboardText));
        try
        {
            if (recoveryOnly)
            {
                control.WiredEnabled = true;
                control.WirelessEnabled = false;
                control.Router.Begin(phone.Udid, ReverseControlMode.Usb);
                KeyboardCall(main, "FocusControlDevice", phone.Udid, (nint)0);
                SetMapping(false);
                goto Recovery;
            }
            foreach (var mode in new[] { ReverseControlMode.Usb, ReverseControlMode.Wireless })
            {
                control.WiredEnabled = mode == ReverseControlMode.Usb;
                control.WirelessEnabled = mode == ReverseControlMode.Wireless;
                control.Router.Begin(phone.Udid, mode);
                KeyboardCall(main, "FocusControlDevice", phone.Udid, (nint)0);
                SetMapping(true);
                MappingAssert(vm.GetMappingTargetStatus() == "MappingReady", "Fixture mapping route is not ready.");
                TestDockShortcutCompatibility(main, phone, packets, Key, Finish);
                packets.SetLength(0);
                foreach (var letter in new[] { 0x43, 0x56 })
                { Key(letter, true); AdvanceDispatcher(TimeSpan.FromMilliseconds(20)); Key(letter, false); Finish(); }
                MappingAssert(MappingFrames(packets).Count(f => f.TryGetProperty("points", out _)) == 4,
                    $"{mode}: adding clipboard chords broke plain C/V touch mappings.");
                packets.SetLength(0);
                Key(0xA2, true); Key(0x56, true);
                for (var repeat = 0; repeat < 20; repeat++) Key(0x56, true);
                Key(0xA2, false); Key(0x56, false); FinishClipboard();
                var clipboardFrames = MappingFrames(packets);
                MappingAssert(clipboardFrames.Count == 1 &&
                    clipboardFrames[0].GetProperty("kind").GetString() == "paste_text" &&
                    clipboardFrames[0].GetProperty("text").GetString() == clipboardText,
                    $"{mode}: mapping mode Ctrl+V failed to paste once without mapped touches or modifier leakage.");
                packets.SetLength(0);
                Key(0xA3, true); Key(0x43, true);
                for (var repeat = 0; repeat < 20; repeat++) Key(0x43, true);
                Key(0x43, false); Key(0xA3, false); FinishClipboard();
                clipboardFrames = MappingFrames(packets);
                var copyReports = clipboardFrames.Where(f => f.TryGetProperty("usages", out _))
                    .Select(f => string.Join(",", f.GetProperty("usages").EnumerateArray().Select(v => v.GetInt32()))).ToArray();
                MappingAssert(copyReports.SequenceEqual(new[] { "227", "6,227", "227", "" }) &&
                    clipboardFrames.Count == 5 && clipboardFrames[^1].GetProperty("kind").GetString() == "read_clipboard",
                    $"{mode}: Ctrl+C did not send one released Command+C and refresh the phone clipboard: {string.Join(" | ", clipboardFrames.Select(f => f.GetRawText()))}");
                SetKeyboardField(main, "_isSettingsPanelVisible", true);
                SetKeyboardField(main, "_keyboardFocusedWindow", (Func<nint>)(() => 0));
                packets.SetLength(0);
                Key(0xA2, true); Key(0x43, true); Key(0x43, false); Key(0x56, true); Key(0x56, false); Key(0xA2, false); FinishClipboard();
                MappingAssert(packets.Length == 0, $"{mode}: a Windows editor's copy/paste reached the phone.");
                SetKeyboardField(main, "_isSettingsPanelVisible", false);
                SetKeyboardField(main, "_keyboardFocusedWindow", (Func<nint>)(() => (nint)123));
                Key(0xA2, true); Key(0x56, true); Key(0x56, false); Key(0xA2, false);
                KeyboardCall(main, "ResetKeyboardOwnership");
                AwaitMapping((Task)KeyboardField(main, "_keyboardHandoff")); FinishClipboard();
                MappingAssert(MappingFrames(packets).All(f => !f.TryGetProperty("text", out _)),
                    $"{mode}: an obsolete queued paste survived ownership reset.");
                packets.SetLength(0);
                Key(0xA2, true); Key(0x43, true); Key(0x43, false); Key(0xA2, false);
                var copyStartedDeadline = DateTime.UtcNow.AddSeconds(5);
                while (packets.Length == 0 && DateTime.UtcNow < copyStartedDeadline)
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(1));
                MappingAssert(packets.Length > 0, "Copy did not start before cancellation.");
                KeyboardCall(main, "ResetKeyboardOwnership");
                AwaitMapping((Task)KeyboardField(main, "_keyboardHandoff")); FinishClipboard();
                clipboardFrames = MappingFrames(packets);
                MappingAssert(clipboardFrames.Count > 0 &&
                    clipboardFrames.All(f => !f.TryGetProperty("kind", out var kind) || kind.GetString() != "read_clipboard") &&
                    clipboardFrames[^1].TryGetProperty("usages", out var finalUsages) && finalUsages.GetArrayLength() == 0,
                    $"{mode}: cancelling Copy retained Command or pulled an obsolete clipboard.");
                Console.WriteLine($"PASS {mode}: mapping C/V + Ctrl+C/Ctrl+V, Unicode paste, repeat suppression, Windows editor isolation and stale paste cancellation.");
                packets.SetLength(0);
                for (var i = 0; i < 2; i++)
                {
                    Key(0x57, true); AdvanceDispatcher(TimeSpan.FromMilliseconds(20)); Key(0x57, false); Finish();
                    Key(0xA2, true); Key(0x53, true); Key(0x53, true); Key(0xA2, false); Key(0x53, false); Finish();
                }
                var frames = MappingFrames(packets);
                MappingAssert(frames.Count(f => f.TryGetProperty("points", out _)) == 4 &&
                    frames.Count(f => f.TryGetProperty("state", out _)) == 4 &&
                    frames.All(f => !f.TryGetProperty("usages", out _)),
                    $"{mode}: W / Ctrl+S leaked a keyboard report, mapping or repeated shortcut.");
                // Verify the real built-in Screenshot handler is selected
                // while S is mapped. Hold its busy gate to avoid opening a
                // file dialog or pretending this fixture has a native frame.
                shortcuts[BluetoothShortcutAction.Home] = KeyboardShortcut.Unbound;
                stored[BluetoothShortcutAction.Home] = KeyboardShortcut.Unbound;
                KeyboardCall(main, "ConfigureKeyboardShortcuts", shortcuts);
                var screenshotGate = (SemaphoreSlim)KeyboardField(main, "_screenshotGate");
                var logLines = (Queue<string>)KeyboardField(vm, "_visibleLogLines");
                var busyMessage = IPhoneMirror.App.Localization.LocalizationService.Get("ScreenshotBusy");
                var busyBefore = logLines.Count(line => line.Contains(busyMessage, StringComparison.Ordinal));
                packets.SetLength(0); screenshotGate.Wait();
                try
                {
                    Key(0xA2, true); Key(0x53, true); Key(0x53, true); Key(0x53, false); Key(0xA2, false); Finish();
                    MappingAssert(logLines.Count(line => line.Contains(busyMessage, StringComparison.Ordinal)) == busyBefore + 1 && packets.Length == 0,
                        $"{mode}: Ctrl+S did not exclusively invoke the actual screenshot handler once.");
                }
                finally { screenshotGate.Release(); }
                shortcuts[BluetoothShortcutAction.Home] = new(KeyboardShortcut.Control, 0x53);
                stored[BluetoothShortcutAction.Home] = shortcuts[BluetoothShortcutAction.Home];
                KeyboardCall(main, "ConfigureKeyboardShortcuts", shortcuts);
                packets.SetLength(0);
                for (var i = 0; i < 20; i++)
                    foreach (var vk in new[] { 0x57, 0x41, 0x53, 0x44 })
                    { Key(vk, true); AdvanceDispatcher(TimeSpan.FromMilliseconds(2)); Key(vk, false); AdvanceDispatcher(TimeSpan.FromMilliseconds(2)); }
                Finish();
                frames = MappingFrames(packets);
                MappingAssert(frames.Count(f => f.TryGetProperty("points", out _)) == 160, $"{mode}: rapid WASD lost or repeated touch pairs.");
                packets.SetLength(0);
                for (var quick = 0; quick < 8; quick++) { Key(0x57, true); Key(0x57, false); }
                Finish();
                MappingAssert(MappingFrames(packets).Count(f => f.TryGetProperty("points", out _)) == 16,
                    $"{mode}: a complete press/release queued before dispatch was lost.");
                packets.SetLength(0);
                Key(0x57, true); AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
                for (var i = 0; i < 30; i++) Key(0x57, true);
                foreground = 0;
                KeyboardCall(main, "OnMainKeyboardDeactivated", main, EventArgs.Empty); Finish();
                Key(0x57, false); foreground = hwnd;
                KeyboardCall(main, "OnMainKeyboardActivated", main, EventArgs.Empty); Finish();
                var touches = MappingFrames(packets).Where(f => f.TryGetProperty("points", out _)).ToArray();
                MappingAssert(touches.Length == 2 && touches[1].GetProperty("points")[0].GetProperty("action").GetString() == "up",
                    $"{mode}: loss of focus retained a hold or repeated it.");
                SetMapping(false); packets.SetLength(0);
                Key(0xA2, true); Key(0x56, true); Key(0x56, false); Key(0xA2, false); FinishClipboard();
                MappingAssert(MappingFrames(packets).Count == 1 &&
                    MappingFrames(packets)[0].GetProperty("text").GetString() == clipboardText,
                    $"{mode}: Direct mode clipboard paste regressed.");
                // Repeat on both full HID and the camera-compatible iOS 27 route.
                foreach (var indigo in new[] { false, true })
                {
                    SetKeyboardField(bridge, "<AuthMode>k__BackingField", indigo ? "indigo" : "direct");
                    SetKeyboardField(bridge, "_indigoKeyboard", indigo);
                    // Spanish (Latin America) OEM positions from issue #114, plus
                    // French AZERTY A and extended keypad Divide.
                    foreach (var (vk, scan, expectedUsage) in new[]
                    {
                        (0xDC, 0x29, 0x35), (0xDB, 0x0C, 0x2D), (0xDD, 0x0D, 0x2E),
                        (0xBA, 0x1A, 0x2F), (0xBB, 0x1B, 0x30), (0xC0, 0x27, 0x33),
                        (0xDE, 0x28, 0x34), (0xBF, 0x2B, 0x31), (0xBC, 0x33, 0x36),
                        (0xBE, 0x34, 0x37), (0xBD, 0x35, 0x38), (0xE2, 0x56, 0x64),
                        (0x41, 0x10, 0x14), (0x6F, 0x35, 0x54),
                    })
                    {
                        packets.SetLength(0);
                        var extended = vk == 0x6F;
                        PhysicalKey(vk, scan, true, extended);
                        PhysicalKey(vk, scan, false, extended);
                        Finish();
                        var keyReports = MappingFrames(packets);
                        MappingAssert(keyReports.Count == 2 &&
                            keyReports[0].GetProperty("usages").EnumerateArray().Select(v => v.GetInt32())
                                .SequenceEqual(new[] { expectedUsage }) &&
                            keyReports[1].GetProperty("usages").GetArrayLength() == 0,
                            $"{mode}: VK {vk:X2} scan {scan:X2} did not press and release HID usage {expectedUsage:X2}.");
                    }
                }
                SetKeyboardField(bridge, "<AuthMode>k__BackingField", "direct");
                SetKeyboardField(bridge, "_indigoKeyboard", false);
                Console.WriteLine($"PASS {mode}: physical keys in Spanish (Latin America) and AZERTY, ISO extra key and extended keypad Divide.");
                packets.SetLength(0);
                var writerGate = (SemaphoreSlim)KeyboardField(bridge, "_sendLock");
                writerGate.Wait();
                var readAllowed = true;
                var blockedRead = host.SendReadClipboardAsync(canSend: () => readAllowed);
                readAllowed = false;
                writerGate.Release(); AwaitMapping(blockedRead);
                MappingAssert(packets.Length == 0, $"{mode}: stale clipboard read passed the blocked writer gate.");
                Key(0xA2, true); Key(0x41, true); Key(0x41, false); Key(0xA2, false); Finish();
                frames = MappingFrames(packets);
                MappingAssert(frames.Count == 4 && frames[1].GetProperty("usages").EnumerateArray().Any(v => v.GetInt32() == 4) &&
                    frames[^1].GetProperty("usages").GetArrayLength() == 0, $"{mode}: unmatched Ctrl+A failed normal-input fallback.");
                packets.SetLength(0);
                Key(0xA3, true); Key(0x53, true); Key(0x53, false); Key(0xA3, false); Finish();
                MappingAssert(MappingFrames(packets).Count == 2 && MappingFrames(packets).All(f => f.TryGetProperty("state", out _)),
                    $"{mode}: shortcut modifiers leaked into direct HID.");
                Console.WriteLine($"PASS {mode}: production hook -> router -> configured Home action / mapped hold / direct HID; W+Ctrl+S alternation, 80 WASD pairs, long hold, loss of focus, mapping toggle, Ctrl+A fallback; framed packets inspected.");
            }
            // Reloading bindings invalidates already-recognized actions even
            // if the device, foreground HWND and ownership mode stay the same.
            packets.SetLength(0);
            Key(0xA2, true); Key(0x53, true);
            KeyboardCall(main, "ConfigureKeyboardShortcuts", shortcuts);
            Key(0x53, false); Key(0xA2, false); Finish();
            MappingAssert(packets.Length == 0, "Reloaded shortcuts executed an obsolete queued action.");
            Key(0xA2, true); Key(0x53, true); Key(0x53, false); Key(0xA2, false); Finish();
            MappingAssert(MappingFrames(packets).Count == 2,
                "Reloading shortcuts blocked the next fresh shortcut press.");
            Console.WriteLine("PASS shortcut reload cancels old queued action; fresh press executes once.");
            // A queued action must be revoked even if focus leaves and returns
            // before the dispatcher executes it (the HWND is unchanged again).
            using (var focusGuard = new KeyboardMappingFocusGuard())
            {
                SetKeyboardField(main, "_mappingFocus", focusGuard);
                var invoked = 0;
                KeyboardCall(main, "QueueKeyboardShortcut", (Action)(() => invoked++), (Func<bool>)(() => true));
                SetKeyboardField(focusGuard, "_focusGeneration", focusGuard.Generation + 1);
                Finish();
                MappingAssert(invoked == 0, "Queued shortcut survived a focus-away/back generation change.");
                SetKeyboardField(main, "_mappingFocus", null);
            }
            Console.WriteLine("PASS queued shortcut focus-away/back cancellation.");
            Recovery:
            TestUsbSystemShortcutSequence(main);
            TestIndependentKeyboardReconnect(main, control, packets, hwnd, value => foreground = value, Key, Finish);
            TestKeyboardAvailabilityRecovery(main, packets, phone.Udid, hwnd, value => foreground = value, Key, Finish);
            TestFunctionKeyHookDiagnostics(main, phone.Udid, hwnd, value => foreground = value, Finish);
            TestShortcutReleaseRecoveryWindow(main, packets, phone.Udid, hwnd, value => foreground = value, Finish);
            TestShortcutPressRecoveryWindow(main, packets, phone.Udid, hwnd, value => foreground = value, Finish);
            foreach (var modifier in new[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C })
            {
                KeyboardCall(main, "FocusControlDevice", phone.Udid, (nint)0);
                foreground = hwnd;
                Key(modifier, true);
                foreground = 0;
                for (var offset = 0; offset < 24; offset += 4) Marshal.WriteInt32(data, offset, 0);
                Marshal.WriteInt32(data, 0, modifier);
                Marshal.WriteInt32(data, 8, 0x10); // injected up after focus left
                KeyboardCall(main, "KeyboardHookProcedure", 0, (nint)0x101, data);
                Finish();
                MappingAssert(router.PressedModifiers == 0 && !router.HasRetiredKeys,
                    $"Injected release after blur left modifier {modifier:X} stuck.");
            }
            foreground = hwnd;
            KeyboardCall(main, "FocusControlDevice", phone.Udid, (nint)0);
            Finish();
            Console.WriteLine("PASS injected releases after blur: all eight modifiers clear their old ownership.");
            TestKeyboardHookRecovery(main, packets, Key, Finish);
            TestBluetoothKeyboardTransportGates();
            packets.SetLength(0);
            Key(0x41, true);
            Key(0xA2, true); Key(0x53, true); // close before the queued action runs
            KeyboardCall(main, "DisposeKeyboardMapping");
            AwaitMapping((Task)KeyboardField(main, "_keyboardHandoff")); Finish();
            var closing = MappingFrames(packets);
            MappingAssert(router.Mode == KeyboardInputMode.None && closing.Count == 2 &&
                closing[0].GetProperty("usages").GetArrayLength() == 1 && closing[1].GetProperty("usages").GetArrayLength() == 0,
                "Closing retained a direct key or executed an obsolete queued shortcut.");
            Key(0x41, false); Key(0x53, false); Key(0xA2, false);
            Console.WriteLine("PASS close during queued shortcut: captured direct session released, retired ups ignored, obsolete action cancelled.");
        }
        finally
        {
            main.Activated += activated;
            main.Deactivated += deactivated;
            main.PreviewGotKeyboardFocus += keyboardFocus;
            Marshal.FreeHGlobal(data);
            KeyboardCall(main, "ResetKeyboardOwnership"); AwaitMapping((Task)KeyboardField(main, "_keyboardHandoff"));
            SetKeyboardField(vm, "_isCapturing", false); sessions.Remove(phone.Udid);
            controls.Clear(); SetKeyboardField(preview, "_window", (nint)0);
            SetKeyboardField(bridge, "_stdin", null); SetKeyboardField(bridge, "<IsReady>k__BackingField", false);
            CloseWorkspaceTestWindow(main); app.Shutdown();
        }
    }
}
