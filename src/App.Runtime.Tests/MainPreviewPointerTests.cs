using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using IPhoneMirror.App.Models;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestMainPreviewPointerRoute(MainWindow window, DeviceViewModel device,
        MemoryStream packets, string context)
    {
        var vm = KeyboardField(window, "_viewModel");
        var preview = (FrameworkElement)window.FindName("MainPreviewHost");
        var foregroundProvider = KeyboardField(window, "_keyboardForegroundWindow");
        var previousWidth = KeyboardField(vm, "_sourceVideoWidth");
        var previousHeight = KeyboardField(vm, "_sourceVideoHeight");
        var previousTitle = window.Title;
        var previousShowInTaskbar = window.ShowInTaskbar;
        var previousTopmost = window.Topmost;
        var main = new WindowInteropHelper(window).Handle;
        nint foreground = main;
        SetKeyboardField(window, "_keyboardForegroundWindow", (Func<nint>)(() => foreground));
        SetKeyboardField(vm, "_selectedDevice", device);
        SetKeyboardField(vm, "_sourceVideoWidth", 390u);
        SetKeyboardField(vm, "_sourceVideoHeight", 844u);
        KeyboardCall(window, "FocusControlDevice", device.Udid, (nint)0);
        preview.Visibility = Visibility.Visible;
        preview.Width = 300;
        preview.Height = 600;
        window.UpdateLayout();
        KeyboardCall(preview, "SetPresentationVisible", true);
        var hwnd = (nint)KeyboardField(preview, "WindowHandle");
        var editorHost = (Panel)window.FindName("MainContentGrid");
        var localButton = new Button { Width = 32, Height = 24,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        try
        {
            InteractionAssert(hwnd != 0 && (bool)KeyboardField(preview, "CapturePointerInput"),
                $"{context}: main preview must own an enabled native input surface.");
            InteractionAssert(PreviewPointerGetClientRect(hwnd, out var bounds) && bounds.Right > 10,
                $"{context}: native preview must have usable client dimensions.");
            var x = bounds.Right / 2;
            var y = bounds.Bottom / 2;
            void Send(int message, int px, int py) => PreviewStyleSendMessage(hwnd, message,
                message is 0x0201 or 0x0200 ? (nint)1 : 0,
                (nint)((py << 16) | (px & 0xffff)));
            void Click()
            {
                Send(0x0201, x, y);
                Send(0x0202, x, y);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            }

            // Use SendMessage through the actual HwndHost subclass and production
            // event subscription. Only the bridge writer and foreground snapshot
            // are faked; no phone receives input and no global mouse input is used.
            window.ShowInTaskbar = true;
            window.Topmost = true;
            window.Title = "iPhoneMirror preview pointer regression";
            ActivateMappingTestWindow(window);
            // Use a local focus target that is available in every workspace layout.
            editorHost.Children.Add(localButton);
            window.UpdateLayout();
            InteractionAssert(localButton.Focus(), $"{context}: could not focus the local fixture button.");
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            InteractionAssert((bool)KeyboardCall(window, "IsMainKeyboardEditorFocused")!,
                $"{context}: button focus must initially keep keyboard input local.");
            packets.SetLength(0);
            Click();
            var touches = ReadPreviewTouchPackets(packets);
            InteractionAssert(touches.Select(p => p.Action).SequenceEqual(new[] { "down", "up" }) &&
                touches.All(p => Math.Abs(p.X - 0.5) < 0.01 && Math.Abs(p.Y - 0.5) < 0.01),
                $"{context}: a main-preview click must send down/up at the displayed center.");
            InteractionAssert(!(bool)KeyboardCall(window, "IsMainKeyboardEditorFocused")!,
                $"{context}: clicking the native preview must restore keyboard focus from the local button.");

            packets.SetLength(0);
            Send(0x0201, x, y);
            // Capture can leave a queued hover from another button state.
            // It must not replace a drag sample sent directly to the preview.
            InteractionAssert(UnfixPostMessage(hwnd, 0x0200, 0, 0), "Could not queue the hover fixture.");
            Send(0x0200, x, y + 30);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            Send(0x0202, x, y + 30);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            touches = ReadPreviewTouchPackets(packets);
            InteractionAssert(touches.Select(p => p.Action).SequenceEqual(new[] { "down", "move", "up" }) &&
                touches[1].Y > touches[0].Y,
                $"{context}: a main-preview drag must preserve the contact and movement. Packets {string.Join(", ", touches)}");

            packets.SetLength(0);
            Send(0x0201, x, y);
            Send(0x0200, x, y + 20);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            Send(0x0202, -10, y);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            touches = ReadPreviewTouchPackets(packets);
            InteractionAssert(touches.Select(p => p.Action).SequenceEqual(new[] { "down", "move", "up" }) &&
                touches[^1].X == touches[^2].X && touches[^1].Y == touches[^2].Y,
                $"{context}: releasing outside the image must lift the touch at its last valid position.");

            packets.SetLength(0);
            Send(0x0201, x, y);
            PreviewStyleSendMessage(hwnd, 0x001F, 0, 0); // WM_CANCELMODE
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            InteractionAssert(ReadPreviewTouchPackets(packets).Select(p => p.Action)
                .SequenceEqual(new[] { "down", "up" }),
                $"{context}: losing capture must release the active touch.");

            packets.SetLength(0);
            foreground = 0;
            Click();
            InteractionAssert(ReadPreviewTouchPackets(packets).Length == 0,
                $"{context}: background main-preview clicks must stay blocked.");
            foreground = main;
            Click();
            InteractionAssert(ReadPreviewTouchPackets(packets).Length == 2,
                $"{context}: touch must resume after returning to the main window.");
            TestNativePreviewWheel(window, (Controls.NativePreviewHost)preview, packets, bounds.Right, bounds.Bottom, context);
            TestNativeMouseShortcuts(window, packets, hwnd, x, y, context);
            TestFivePointPreview(window, device, packets, hwnd, context);
            Console.WriteLine($"{context}: native main-preview click, drag, cancellation and focus checks passed.");
        }
        finally
        {
            editorHost.Children.Remove(localButton);
            KeyboardCall(preview, "ReleasePointerCapture");
            KeyboardCall(preview, "SetPresentationVisible", false);
            preview.ClearValue(UIElement.VisibilityProperty);
            preview.ClearValue(FrameworkElement.WidthProperty);
            preview.ClearValue(FrameworkElement.HeightProperty);
            SetKeyboardField(vm, "_sourceVideoWidth", previousWidth);
            SetKeyboardField(vm, "_sourceVideoHeight", previousHeight);
            SetKeyboardField(window, "_keyboardForegroundWindow", foregroundProvider);
            window.Title = previousTitle;
            window.ShowInTaskbar = previousShowInTaskbar;
            window.Topmost = previousTopmost;
        }
    }

    private static void TestStandaloneNativePreviewWheel(MainWindow window, DeviceViewModel device,
        MemoryStream packets, string context)
    {
        var vm = KeyboardField(window, "_viewModel");
        var foreground = KeyboardField(window, "_keyboardForegroundWindow");
        var previousWidth = KeyboardField(vm, "_sourceVideoWidth");
        var previousHeight = KeyboardField(vm, "_sourceVideoHeight");
        using var preview = new Controls.NativePreviewHost { CapturePointerInput = true };
        var surface = new Window
        {
            Width = 340, Height = 620, Left = 24, Top = 32,
            WindowStartupLocation = WindowStartupLocation.Manual, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, Topmost = true, Content = preview,
        };
        try
        {
            surface.Show();
            ActivateMappingTestWindow(surface);
            preview.SetPresentationVisible(true);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            SetKeyboardField(window, "_keyboardForegroundWindow", (Func<nint>)(() => new WindowInteropHelper(window).Handle));
            SetKeyboardField(vm, "_sourceVideoWidth", 390u);
            SetKeyboardField(vm, "_sourceVideoHeight", 844u);
            KeyboardCall(window, "FocusControlDevice", device.Udid, (nint)0);
            preview.PointerInput += (sender, input) => KeyboardCall(window, "OnControlPointerInput", sender, input);
            InteractionAssert(PreviewPointerGetClientRect(preview.WindowHandle, out var bounds) && bounds.Right > 10,
                $"{context}: standalone preview has no usable bounds.");
            TestNativePreviewWheel(window, preview, packets, bounds.Right, bounds.Bottom, context, testGestureTransitions: true);
        }
        finally
        {
            surface.Close();
            SetKeyboardField(window, "_keyboardForegroundWindow", foreground);
            SetKeyboardField(vm, "_sourceVideoWidth", previousWidth);
            SetKeyboardField(vm, "_sourceVideoHeight", previousHeight);
        }
    }

    private static void TestNativePreviewWheel(MainWindow window, Controls.NativePreviewHost preview, MemoryStream packets,
        int width, int height, string context, bool testGestureTransitions = false)
    {
        var hwnd = preview.WindowHandle;
        PreviewWheelPoint ToScreen(int clientX, int clientY)
        {
            var point = new PreviewWheelPoint { X = clientX, Y = clientY };
            InteractionAssert(PreviewWheelClientToScreen(hwnd, ref point), $"{context}: preview client origin unavailable.");
            return point;
        }
        // Toolbars can occupy part of the fixture window. Pick a visible point
        // away from the previous click so the wheel origin test stays meaningful.
        var (x, y) = (from row in new[] { height / 2, height * 2 / 5, height * 3 / 5 }
                      from col in new[] { width * 3 / 5, width * 2 / 5 }
                      where PreviewWheelWindowFromPoint(ToScreen(col, row)) == hwnd
                      select (col, row)).FirstOrDefault();
        InteractionAssert(x != 0, $"{context}: preview wheel test could not find a visible point on its native surface.");
        var expected = Services.PreviewCoordinateMapper.Normalize(x, y, width, height, 390, 844)!.Value;
        var state = KeyboardCall(window, "GetUsbTouchPointerState", KeyboardField(window, "ActiveInputDeviceUdid"))!;
        Controls.PreviewPointerEventArgs? dispatched = null;
        nint hit = 0;
        void Observe(object? sender, Controls.PreviewPointerEventArgs input)
        {
            if (input.Kind == Controls.PreviewPointerKind.Wheel) dispatched = input;
        }
        void Wheel(int delta, int clientX, int clientY)
        {
            var point = ToScreen(clientX, clientY);
            hit = PreviewWheelWindowFromPoint(point);
            PreviewStyleSendMessage(hwnd, 0x020A, (nint)(delta << 16),
                (nint)((point.Y << 16) | (point.X & 0xffff)));
        }

        void WaitForRelease()
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(2) &&
                ((bool)KeyboardField(state, "WheelDraining") ||
                 !ReadPreviewTouchPackets(packets).Any(p => p.Action == "up")))
                AdvanceDispatcher(TimeSpan.FromMilliseconds(20));
        }

        preview.PointerInput += Observe;
        try
        {
            foreach (var delta in new[] { -120, 120 })
            {
                packets.SetLength(0);
                dispatched = null;
                Wheel(delta, x, y);
                InteractionAssert(dispatched?.X == x && dispatched.Y == y,
                    $"{context}: expected wheel at ({x},{y}), got ({dispatched?.X},{dispatched?.Y}); hit={hit:x}, preview={hwnd:x}.");
                WaitForRelease();
                var touches = ReadPreviewTouchPackets(packets);
                InteractionAssert(touches.Length >= 3 && touches[0].Action == "down" && touches[^1].Action == "up" &&
                    touches.All(p => Math.Abs(p.X - expected.X) < 0.01) &&
                    Math.Abs(touches[0].Y - expected.Y) < 0.01 &&
                    Math.Sign(touches[^1].Y - touches[0].Y) == Math.Sign(delta),
                    $"{context}: wheel delta {delta} must drag from ({expected.X:F3},{expected.Y:F3}). " +
                    $"Contacts={string.Join(", ", touches.Select(p => $"{p.Action}({p.X:F3},{p.Y:F3})/{p.Id}"))}.");
            }

            if (testGestureTransitions) TestGestureTransitions();

            packets.SetLength(0);
            dispatched = null;
            Wheel(120, -5, y);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            InteractionAssert(dispatched is null && ReadPreviewTouchPackets(packets).Length == 0,
                $"{context}: a focused preview must not send the wheel from outside the native surface.");
            Console.WriteLine($"{context}: native wheel input checks passed.");
        }
        finally
        {
            preview.PointerInput -= Observe;
        }

        void TestGestureTransitions()
        {
            packets.SetLength(0);
            // Match the geometry forwarded by a portrait source in an
            // independent preview turned clockwise into landscape.
            KeyboardCall(window, "FocusControlDevice", KeyboardField(window, "ActiveInputDeviceUdid"), (nint)0);
            var rotated = new Controls.PreviewPointerEventArgs(Controls.PreviewPointerKind.Wheel,
                400, 100, 0, 120, 800, 400, 800, 400, 1);
            KeyboardCall(window, "OnControlPointerInput", preview, rotated);
            WaitForRelease();
            var rotatedTouches = ReadPreviewTouchPackets(packets);
            InteractionAssert(rotatedTouches.Length >= 3 &&
                rotatedTouches.All(p => Math.Abs(p.Y - 0.5) < 0.01) &&
                rotatedTouches.Any(p => p.Action == "move" && p.X > rotatedTouches[0].X),
                $"{context}: rotated wheel did not follow the mouse drag axis. " +
                string.Join(", ", rotatedTouches.Select(p => $"{p.Action}({p.X:F3},{p.Y:F3})")));

            packets.SetLength(0);
            Wheel(120, x, y);
            var clickPosition = (nint)((y << 16) | (x & 0xffff));
            PreviewStyleSendMessage(hwnd, 0x0201, 1, clickPosition);
            WaitForRelease();
            var overlapping = ReadPreviewTouchPackets(packets);
            var mouse = overlapping.Where(p => p.Id == 1).ToArray();
            var wheel = overlapping.Where(p => p.Id != 1).ToArray();
            InteractionAssert(mouse.Select(p => p.Action).SequenceEqual(new[] { "down" }) &&
                wheel.Select(p => p.Action).SequenceEqual(new[] { "down", "up" }) && wheel[0].Id == wheel[1].Id,
                $"{context}: pressing the mouse while scrolling must release only the wheel's contact.");
            PreviewStyleSendMessage(hwnd, 0x0207, 0, clickPosition);
            PreviewStyleSendMessage(hwnd, 0x0208, 0, clickPosition);
            var afterSecondButton = ReadPreviewTouchPackets(packets).Where(p => p.Id == 1).Select(p => p.Action).ToArray();
            InteractionAssert(afterSecondButton.SequenceEqual(new[] { "down" }),
                $"{context}: a second mouse button interrupted the held touch ({string.Join(", ", afterSecondButton)}).");
            PreviewStyleSendMessage(hwnd, 0x0202, 0, clickPosition);
            Console.WriteLine($"{context}: rotated wheel and overlapping mouse-button contacts passed.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PreviewWheelPoint { internal int X, Y; }

    [DllImport("user32.dll", EntryPoint = "ClientToScreen")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PreviewWheelClientToScreen(nint hwnd, ref PreviewWheelPoint point);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint PreviewWheelWindowFromPoint(PreviewWheelPoint point);

    private static void TestNativeMouseShortcutRoute(MainWindow window, DeviceViewModel device,
        MemoryStream packets, string context)
    {
        var preview = (Controls.NativePreviewHost)window.FindName("MainPreviewHost");
        var foreground = KeyboardField(window, "_keyboardForegroundWindow");
        var focus = KeyboardField(window, "_keyboardFocusedWindow");
        var vm = KeyboardField(window, "_viewModel");
        var previousWidth = KeyboardField(vm, "_sourceVideoWidth");
        var previousHeight = KeyboardField(vm, "_sourceVideoHeight");
        try
        {
            SetKeyboardField(vm, "_sourceVideoWidth", 390u);
            SetKeyboardField(vm, "_sourceVideoHeight", 844u);
            SetKeyboardField(window, "_keyboardForegroundWindow",
                (Func<nint>)(() => new WindowInteropHelper(window).Handle));
            SetKeyboardField(window, "_keyboardFocusedWindow", (Func<nint>)(() => preview.WindowHandle));
            KeyboardCall(window, "FocusControlDevice", device.Udid, (nint)0);
            preview.Visibility = Visibility.Visible;
            preview.Width = 300;
            preview.Height = 600;
            window.UpdateLayout();
            KeyboardCall(preview, "SetPresentationVisible", true);
            InteractionAssert(preview.WindowHandle != 0 && preview.CapturePointerInput,
                $"{context}: native shortcut test requires an enabled HWND.");
            TestNativeMouseShortcuts(window, packets, preview.WindowHandle, 100, 200, context);
            TestIndependentNativeMouseShortcuts(window, device, packets, context);
            Console.WriteLine($"{context}: main/independent right, middle and side shortcuts, modifier chords and menu priority passed.");
        }
        finally
        {
            preview.ReleasePointerCapture();
            preview.SetPresentationVisible(false);
            preview.ClearValue(UIElement.VisibilityProperty);
            preview.ClearValue(FrameworkElement.WidthProperty);
            preview.ClearValue(FrameworkElement.HeightProperty);
            SetKeyboardField(window, "_keyboardForegroundWindow", foreground);
            SetKeyboardField(window, "_keyboardFocusedWindow", focus);
            SetKeyboardField(vm, "_sourceVideoWidth", previousWidth);
            SetKeyboardField(vm, "_sourceVideoHeight", previousHeight);
        }
    }

    private static void TestIndependentNativeMouseShortcuts(MainWindow window, DeviceViewModel device,
        MemoryStream packets, string context)
    {
        var type = typeof(Windows.NativePreviewWindow);
        var constructor = type.GetConstructors(KeyboardTestMembers).Single();
        var parameters = constructor.GetParameters();
        var args = parameters.Select(p => p.DefaultValue).ToArray();
        object?[] required = [390u, 844u, "Mouse shortcut regression", (Func<nint, bool>)(_ => true),
            (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
        Array.Copy(required, args, required.Length);
        void Set(string name, object value) => args[Array.FindIndex(parameters, p => p.Name == name)] = value;
        var touchEnabled = true;
        Set("isUsbControlEnabled", (Func<bool>)(() => touchEnabled));
        Set("isReverseControlEnabled", (Func<nint, bool>)(_ => !touchEnabled));
        Set("pointerInput", (Action<Controls.PreviewPointerEventArgs>)(e =>
            KeyboardCall(window, "OnIndependentPointerInput", device.Udid, e)));
        Set("keyboardInput", (Action<Controls.PreviewKeyboardEventArgs>)(e =>
            KeyboardCall(window, "OnIndependentKeyboardInput", device.Udid, e)));
        using var preview = (Windows.NativePreviewWindow)constructor.Invoke(args);
        preview.TrySwipeBackRightClick = (hwnd, input) =>
            (bool)KeyboardCall(window, "TryHandleIndependentSwipeBack", hwnd, input)!;
        // Wired/wireless touch input is admitted only in fixed or full-screen previews.
        SetKeyboardField(preview, "_isFixed", true);
        var handle = preview.Handle;
        InteractionAssert(PreviewPointerGetClientRect(handle, out var bounds) && bounds.Right > 10 && bounds.Bottom > 10,
            $"{context}: independent regression window has no usable client area.");
        var centerX = bounds.Right / 2;
        var centerY = bounds.Bottom / 2;
        var foreground = KeyboardField(window, "_keyboardForegroundWindow");
        SetKeyboardField(preview, "_inputForegroundWindow", (Func<nint>)(() => handle));
        SetKeyboardField(window, "_keyboardForegroundWindow", (Func<nint>)(() => handle));
        SetKeyboardField(window, "_activeControlWindow", handle);
        SetKeyboardField(window, "_activeControlUdid", device.Udid);
        try
        {
            TestNativeMouseShortcuts(window, packets, handle, centerX, centerY, context + "/independent");
            TestBackgroundInput(window, preview, device, packets, centerX, centerY, context);
            // Exercise Bluetooth's native right-button forwarding with the same
            // in-memory action transport; no real Bluetooth device is needed.
            touchEnabled = false;
            TestNativeMouseShortcuts(window, packets, handle, centerX, centerY, context + "/independent-bluetooth");
            touchEnabled = true;
            var bindings = (Dictionary<Services.BluetoothShortcutAction, Services.KeyboardShortcut>)
                KeyboardField(window, "_bluetoothShortcuts");
            var saved = new Dictionary<Services.BluetoothShortcutAction, Services.KeyboardShortcut>(bindings);
            try
            {
                foreach (var action in bindings.Keys.ToArray()) bindings[action] = Services.KeyboardShortcut.Unbound;
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                bindings[Services.BluetoothShortcutAction.Home] = Services.KeyboardShortcut.HomeDefault;
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                packets.SetLength(0);
                var position = (nint)((centerY << 16) | centerX);
                PreviewStyleSendMessage(handle, 0x0204, 0, position);
                PreviewStyleSendMessage(handle, 0x0205, 0, position);
                var menu = (System.Windows.Controls.ContextMenu)KeyboardField(preview, "_contextMenu");
                InteractionAssert(menu.IsOpen && ReadShortcutPackets(packets).Length == 0,
                    $"{context}: independent right-click must prefer the menu even with Home bound.");
                menu.IsOpen = false;

                bindings[Services.BluetoothShortcutAction.Home] = Services.KeyboardShortcut.Unbound;
                bindings[Services.BluetoothShortcutAction.SwipeBack] = Services.KeyboardShortcut.HomeDefault;
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                preview.UpdateDeviceAppearance(device.ProductType, Services.DeviceAppearance.Unknown);
                var frame = Services.DeviceFrameCatalog.Find(device.ProductType)!;
                SetKeyboardField(preview, "_phoneFrameHitTest", new Services.DeviceFrameHitTest(frame));
                SetKeyboardField(preview, "_phoneFrameEnabled", true);
                packets.SetLength(0);
                PreviewStyleSendMessage(handle, 0x0204, 0, 0); // housing at the upper-left corner
                PreviewStyleSendMessage(handle, 0x0205, 0, 0);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(300));
                InteractionAssert(menu.IsOpen && ReadShortcutPackets(packets).Length == 0,
                    $"{context}: right-clicking the phone housing must open the window menu without a swipe.");
                menu.IsOpen = false;
            }
            finally
            {
                bindings.Clear();
                foreach (var pair in saved) bindings[pair.Key] = pair.Value;
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
            }
        }
        finally
        {
            SetKeyboardField(window, "_activeControlWindow", (nint)0);
            SetKeyboardField(window, "_activeControlUdid", null);
            SetKeyboardField(window, "_keyboardForegroundWindow", foreground);
        }
    }

    private static void TestNativeMouseShortcuts(MainWindow window, MemoryStream packets,
        nint hwnd, int x, int y, string context)
    {
        void WaitForShortcutCompletion()
        {
            // These are asynchronous commands with a timed down/up pulse.
            // A fixed 200 ms dispatcher turn can end before the release or
            // state restoration on a busy desktop, leaking work into the next click.
            var gate = (SemaphoreSlim)KeyboardField(window, "_systemShortcutGate");
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                AdvanceDispatcher(TimeSpan.FromMilliseconds(20));
                if (ReadShortcutPackets(packets).Length >= 2 && gate.CurrentCount == 1) return;
            } while (timeout.Elapsed < TimeSpan.FromSeconds(2));
        }

        var bindings = (Dictionary<Services.BluetoothShortcutAction, Services.KeyboardShortcut>)
            KeyboardField(window, "_bluetoothShortcuts");
        var saved = new Dictionary<Services.BluetoothShortcutAction, Services.KeyboardShortcut>(bindings);
        try
        {
            foreach (var action in bindings.Keys.ToArray()) bindings[action] = Services.KeyboardShortcut.Unbound;
            if (!context.EndsWith("/independent-bluetooth"))
            {
                KeyboardCall(window, "FocusControlDevice", KeyboardField(window, "ActiveInputDeviceUdid"),
                    context.EndsWith("/independent") ? hwnd : (nint)0);
                TestFingerShortcuts(window, bindings, packets, hwnd, x, y, context);
                if (!context.EndsWith("/independent"))
                {
                    KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                    AwaitMapping((Task)KeyboardField(window, "_keyboardHandoff"));
                    packets.SetLength(0);
                    var point = (nint)((y << 16) | (x & 0xffff));
                    foreach (var (down, up) in new[] { (0x0204, 0x0205), (0x0207, 0x0208) })
                    {
                        PreviewStyleSendMessage(hwnd, down, 0, point);
                        PreviewStyleSendMessage(hwnd, up, 0, point);
                    }
                    AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                    InteractionAssert(ReadPreviewTouchPackets(packets).Length == 0,
                        $"{context}: unbound right/middle clicks tapped the device.");
                }
                bindings[Services.BluetoothShortcutAction.SwipeBack] = Services.KeyboardShortcut.HomeDefault;
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                AwaitMapping((Task)KeyboardField(window, "_keyboardHandoff"));
                packets.SetLength(0);
                var position = (nint)((y << 16) | (x & 0xffff));
                PreviewStyleSendMessage(hwnd, 0x0204, 0, position);
                PreviewStyleSendMessage(hwnd, 0x0205, 0, position);
                WaitForShortcutCompletion();
                var touches = ReadPreviewTouchPackets(packets);
                InteractionAssert(touches.Length >= 3 && touches[0].Action == "down" && touches[^1].Action == "up" &&
                    touches[1..^1].All(p => p.Action == "move") &&
                    touches.All(p => p.Id == touches[0].Id && Math.Abs(p.Y - .5) < .001) &&
                    touches[0].X is >= 0 and <= .003 && touches[^1].X >= .5 &&
                    touches.Zip(touches.Skip(1)).All(pair => pair.Second.X >= pair.First.X) &&
                    ReadShortcutPackets(packets).All(frame => frame.TryGetProperty("points", out var points) &&
                        points.GetArrayLength() == 1 && points[0].GetProperty("edgeSwipe").GetBoolean()),
                    $"{context}: one right click must produce one complete left-edge swipe without a Home press. " +
                    $"Touch packets: {touches.Length}. Click: ({x}, {y}).");

                var vm = (ViewModels.MainViewModel)KeyboardField(window, "_viewModel");
                var target = (string)KeyboardField(window, "ActiveInputDeviceUdid");
                var swipeRoute = vm.CaptureNavigationRoute(target, () => true);
                var tapRoute = vm.CaptureNavigationRoute(target, () => true, edgeSwipe: false);
                var frame = BackButtonFrame(420, 900, 22, 76);
                var readFrame = (Func<Interop.VideoFrame?>)(() => frame);
                packets.SetLength(0);
                AwaitMapping((Task)KeyboardCall(window, "SendSwipeBackAsync", swipeRoute, tapRoute, readFrame, false)!);
                touches = ReadPreviewTouchPackets(packets);
                InteractionAssert(touches.Length == 2 && touches[0].Action == "down" && touches[1].Action == "up" &&
                    touches.All(touch => Math.Abs(touch.X * 420 - 26.5) < 2 &&
                                         Math.Abs(touch.Y * 900 - 76) < 2) &&
                    ReadShortcutPackets(packets).All(packet => !packet.GetProperty("points")[0].TryGetProperty("edgeSwipe", out _)),
                    $"{context}: a recognized back button must send one tap with no edge swipe.");

                var landscape = BackButtonFrame(960, 720, 297, 56, sidebar: 279) with { DeviceOrientationTurns = 1 };
                readFrame = () => landscape;
                packets.SetLength(0);
                AwaitMapping((Task)KeyboardCall(window, "SendSwipeBackAsync", swipeRoute, tapRoute, readFrame, true)!);
                touches = ReadPreviewTouchPackets(packets);
                InteractionAssert(touches.Length == 2 &&
                    touches.All(touch => Math.Abs(touch.X * 720 - 56) < 2 &&
                                         Math.Abs((1 - touch.Y) * 960 - 301.5) < 2),
                    $"{context}: a landscape iPad back button must be tapped in the touch service's portrait coordinates.");
                bindings[Services.BluetoothShortcutAction.SwipeBack] = Services.KeyboardShortcut.Unbound;
            }
            foreach (var (button, down, up) in new[]
            {
                (Services.KeyboardShortcut.MouseRight, 0x0204, 0x0205),
                (Services.KeyboardShortcut.MouseMiddle, 0x0207, 0x0208),
                (Services.KeyboardShortcut.MouseXButton1, 0x020B, 0x020C),
                (Services.KeyboardShortcut.MouseXButton2, 0x020B, 0x020C),
            })
            foreach (var modifiers in new[] { 0u, Services.KeyboardShortcut.Control })
            {
                if (context.EndsWith("/independent") && button == Services.KeyboardShortcut.MouseRight) continue;
                KeyboardCall(window, "FocusControlDevice", KeyboardField(window, "ActiveInputDeviceUdid"),
                    context.Contains("/independent") ? hwnd : (nint)0);
                bindings[Services.BluetoothShortcutAction.Home] = new(modifiers, button);
                KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
                AwaitMapping((Task)KeyboardField(window, "_keyboardHandoff"));
                packets.SetLength(0);
                var router = (Services.KeyboardInputRouter)KeyboardField(window, "_keyboardRouter");
                var modifier = new Services.MappedKey(0xA2, 0, false);
                Services.KeyboardPressRoute Resolve(Services.MappedKey key, bool chord) =>
                    throw new InvalidOperationException("Mouse shortcut leaked its Ctrl prefix.");
                if (modifiers != 0) router.RouteEvent(modifier, true, Resolve, (_, _) => { });
                var mouseData = button == Services.KeyboardShortcut.MouseXButton1 ? (nint)(1 << 16) :
                    button == Services.KeyboardShortcut.MouseXButton2 ? (nint)(2 << 16) : 0;
                var position = (nint)((y << 16) | (x & 0xffff));
                // Deliver a complete click before queued shortcut execution, including
                // the synchronous WM_CAPTURECHANGED produced by ReleaseCapture.
                PreviewStyleSendMessage(hwnd, down, mouseData, position);
                var generation = router.Generation;
                PreviewStyleSendMessage(hwnd, up, mouseData, position);
                InteractionAssert(router.Generation == generation,
                    $"{context}/{button}: normal mouse release reset keyboard ownership.");
                WaitForShortcutCompletion();
                var frames = ReadShortcutPackets(packets);
                InteractionAssert(frames.Length == 2 && frames.All(f =>
                    f.GetProperty("kind").GetString() == "button_event" &&
                    f.GetProperty("usageCode").GetInt32() == 0x40),
                    $"{context}/{button}/{modifiers}: native mouse shortcut was cancelled or leaked input; frames={string.Join(';', frames.Select(f => f.GetRawText()))}.");
                if (modifiers != 0)
                {
                    packets.SetLength(0);
                    PreviewStyleSendMessage(hwnd, down, mouseData, position);
                    PreviewStyleSendMessage(hwnd, up, mouseData, position);
                    WaitForShortcutCompletion();
                    frames = ReadShortcutPackets(packets);
                    InteractionAssert(frames.Length == 2,
                        $"{context}/{button}: holding Ctrl across clicks lost the second shortcut. " +
                        $"Modifiers={router.PressedModifiers}, generation={generation}->{router.Generation}, " +
                        $"frames={string.Join(';', frames.Select(f => f.GetRawText()))}.");
                    router.RouteEvent(modifier, false, Resolve, (_, _) => { });
                }
                else
                {
                    foreach (var cancel in new[] { 0x001F, 0x0215 }) // cancel mode / stolen capture
                    {
                        packets.SetLength(0);
                        PreviewStyleSendMessage(hwnd, down, mouseData, position);
                        PreviewStyleSendMessage(hwnd, cancel, 0, 0);
                        PreviewStyleSendMessage(hwnd, up, mouseData, position);
                        AdvanceDispatcher(TimeSpan.FromMilliseconds(200));
                        InteractionAssert(!ReadShortcutPackets(packets).Any(f =>
                            f.GetProperty("kind").GetString() == "button_event" &&
                            f.GetProperty("state").GetString() == "down"),
                            $"{context}/{button}: cancelled mouse click executed a stale shortcut.");
                        // An uncaptured right release may open the independent menu.
                        if (context.EndsWith("/independent"))
                            PreviewStyleSendMessage(hwnd, 0x001F, 0, 0);
                    }
                }
            }
        }
        finally
        {
            bindings.Clear();
            foreach (var pair in saved) bindings[pair.Key] = pair.Value;
            KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
        }
    }

    private static (string Action, double X, double Y, int Id)[] ReadPreviewTouchPackets(MemoryStream packets)
    {
        using var copy = new MemoryStream(packets.ToArray());
        using var reader = new BinaryReader(copy);
        var result = new List<(string, double, double, int)>();
        while (copy.Position < copy.Length)
        {
            using var doc = JsonDocument.Parse(reader.ReadBytes(reader.ReadInt32()));
            if (!doc.RootElement.TryGetProperty("points", out var points)) continue;
            foreach (var point in points.EnumerateArray())
                result.Add((point.GetProperty("action").GetString()!,
                    point.GetProperty("normalizedX").GetDouble(), point.GetProperty("normalizedY").GetDouble(),
                    point.GetProperty("pointerId").GetInt32()));
        }
        return result.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PreviewPointerRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "GetClientRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PreviewPointerGetClientRect(nint hwnd, out PreviewPointerRect rect);
}
