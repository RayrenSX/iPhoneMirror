using Expression = System.Linq.Expressions.Expression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    // Real Windows move/resize validation with inert Bluetooth delivery.
    // This checks desktop behavior without advertising or touching a phone.
    private static int RunBluetoothUnfixWindowMove()
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, IsUiPreviewMode = true };
        app.InitializeComponent();
        var constructor = typeof(Windows.NativePreviewWindow).GetConstructors(KeyboardTestMembers).Single();
        var parameters = constructor.GetParameters();
        var values = parameters.Select(p => p.DefaultValue).ToArray();
        object[] required = [390u, 844u, "Bluetooth unfix move regression", (Func<nint, bool>)(_ => true),
            (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
        Array.Copy(required, values, required.Length);
        var pointers = new List<Controls.PreviewPointerEventArgs>();
        values[Array.FindIndex(parameters, p => p.Name == "isReverseControlEnabled")] = (Func<nint, bool>)(_ => true);
        values[Array.FindIndex(parameters, p => p.Name == "pointerInput")] = (Action<Controls.PreviewPointerEventArgs>)pointers.Add;
        using var preview = (Windows.NativePreviewWindow)constructor.Invoke(values);
        try
        {
            preview.BluetoothWindowMouseEnabled = true;
            preview.PrepareForBluetoothControl();
            KeyboardCall(preview, "ShowInitially");
            preview.Activate();
            var until = DateTime.UtcNow.AddSeconds(3);
            while (UnfixForeground() != preview.Handle && DateTime.UtcNow < until)
            {
                AbsoluteLiveForeground(preview.Handle);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(100));
            }
            InteractionAssert(UnfixForeground() == preview.Handle, "Windows refused the test window foreground; movement was not attempted.");
            KeyboardCall(preview, "ToggleFixedWindow");
            pointers.Clear();
            InteractionAssert(UnfixGetWindowRect(preview.Handle, out var before), "Missing native window bounds.");
            void Drag(int x, int y, int dx, int dy)
            {
                MappingSetCursorPos(x, y);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
                InteractionAssert(AbsoluteLiveWindowFromPoint(new AbsoluteLivePoint { X = x, Y = y }) == preview.Handle,
                    "The test window is occluded; refusing to drag another app.");
                var input = Task.Run(() =>
                {
                    UnfixMouse(2, 0, 0, 0, 0);
                    try
                    {
                        Thread.Sleep(120);
                        MappingSetCursorPos(x + dx, y + dy);
                        Thread.Sleep(180);
                    }
                    finally { UnfixMouse(4, 0, 0, 0, 0); }
                });
                AdvanceDispatcher(TimeSpan.FromMilliseconds(650));
                AwaitMapping(input);
            }
            Drag((before.Left + before.Right) / 2, (before.Top + before.Bottom) / 2, 40, 25);
            InteractionAssert(UnfixGetWindowRect(preview.Handle, out var moved) &&
                (moved.Left != before.Left || moved.Top != before.Top), "Unfixed absolute Bluetooth window did not move in the native Windows drag loop.");
            Drag(moved.Right - 2, (moved.Top + moved.Bottom) / 2, 30, 0);
            InteractionAssert(UnfixGetWindowRect(preview.Handle, out var resized) && resized.Right - resized.Left != moved.Right - moved.Left,
                "Unfixed absolute Bluetooth window did not resize in the native Windows sizing loop.");
            InteractionAssert(pointers.All(p => p.Kind == Controls.PreviewPointerKind.Reset),
                "Moving/resizing the unfixed window forwarded input to the device.");
            Console.WriteLine($"PASS native Windows unfix: moved ({before.Left},{before.Top}) -> ({moved.Left},{moved.Top}); width {moved.Right-moved.Left} -> {resized.Right-resized.Left}; no device input.");
            return 0;
        }
        finally
        {
            UnfixMouse(4, 0, 0, 0, 0);
            preview.Dispose();
            app.Shutdown();
        }
    }

    private static int RunPreviewContextMenuTests()
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        typeof(App).GetProperty("IsUiPreviewMode", InteractionMembers)!.SetValue(app, true);
        app.InitializeComponent();
        try
        {
            TestPreviewContextMenus();
            TestUnfixTouchControlWindow();
            TestUnfixMappingAdmission(app);
            TestUnfixMappingAdmission(app, absolute: true);
        }
        finally { app.Shutdown(); }
        return 0;
    }

    private static void TestPreviewContextMenus()
    {
        var settings = ((App)Application.Current).UpdateSettings;
        var previousHomeKey = settings.BluetoothHomeShortcutVirtualKey;
        var previousHomeModifiers = settings.BluetoothHomeShortcutModifiers;
        settings.BluetoothHomeShortcutModifiers = 0;
        var type = typeof(App).Assembly.GetType("IPhoneMirror.App.Windows.NativePreviewWindow", true)!;
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var parameters = constructor.GetParameters();
        var values = parameters.Select(p => p.DefaultValue).ToArray();
        object?[] required = [390u, 844u, "Context menu regression", (Func<nint, bool>)(_ => true),
            (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
        Array.Copy(required, values, required.Length);
        void Set(string name, object value) => values[Array.FindIndex(parameters, p => p.Name == name)] = value;
        var controlEnabled = false;
        var touchEnabled = false;
        Set("isReverseControlEnabled", (Func<nint, bool>)(_ => controlEnabled));
        Set("isUsbControlEnabled", (Func<bool>)(() => touchEnabled));
        var pointerType = parameters.Single(p => p.Name == "pointerInput").ParameterType;
        var pointer = Expression.Parameter(pointerType.GenericTypeArguments[0]);
        var inputs = new List<object>();
        Set("pointerInput", Expression.Lambda(pointerType,
            Expression.Call(Expression.Constant(inputs), typeof(List<object>).GetMethod("Add")!,
                Expression.Convert(pointer, typeof(object))), pointer).Compile());

        // Real HWND and WPF popup, with inert transport callbacks. No phone is needed.
        using var preview = (IDisposable)constructor.Invoke(values);
        var handle = (nint)type.GetProperty("Handle", InteractionMembers)!.GetValue(preview)!;
        var menu = (ContextMenu)InteractionField(preview, "_contextMenu")!;
        var workflowRequests = 0;
        ((Windows.NativePreviewWindow)preview).SetPreviewTools(() => { }, workflow: () => workflowRequests++);
        var workflow = menu.Items.OfType<MenuItem>().Single(item =>
            Equals(item.Header, Localization.LocalizationService.Get("FlowTitle")));
        workflow.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        InteractionAssert(workflowRequests == 1 && inputs.Count == 0, "Workflow menu sent pointer input or opened twice");
        var procedure = type.GetMethod("WindowProcedure", InteractionMembers)!;
        var checks = 0;
        foreach (var layout in new[] { "normal", "fixed", "fullscreen" })
        {
            if (layout == "fixed") type.GetMethod("ToggleFixedWindow", InteractionMembers)!.Invoke(preview, null);
            if (layout == "fullscreen") type.GetMethod("ToggleFullScreen", InteractionMembers)!.Invoke(preview, null);
            foreach (var route in new[]
            {
                (Name: "wired/wireless touch, unbound", Control: true, Touch: true, Menu: true, Bound: false),
                (Name: "touch-only callback, unbound", Control: false, Touch: true, Menu: true, Bound: false),
                (Name: "wired/wireless touch, default Home binding", Control: true, Touch: true, Menu: true, Bound: true),
                (Name: "touch-only callback, default Home binding", Control: false, Touch: true, Menu: true, Bound: true),
                (Name: "Bluetooth", Control: true, Touch: false, Menu: false, Bound: true),
                (Name: "Bluetooth, unbound", Control: true, Touch: false, Menu: false, Bound: false),
                (Name: "view-only", Control: false, Touch: false, Menu: true, Bound: true),
            })
            {
                controlEnabled = route.Control;
                touchEnabled = route.Touch;
                ((App)Application.Current).UpdateSettings.BluetoothHomeShortcutVirtualKey =
                    route.Bound ? (int)Services.KeyboardShortcut.MouseRight : 0;
                foreach (var message in new[] { 0x0204, 0x0205, 0x007B, 0x00A4, 0x00A5 })
                {
                    inputs.Clear();
                    object[] args = [handle, message, (nint)0, (nint)0, false];
                    procedure.Invoke(preview, args);
                    InteractionAssert((bool)args[4] && menu.IsOpen == route.Menu,
                        $"{route.Name}/{layout}: message 0x{message:X4} must be handled with menu open={route.Menu}");
                    if (route.Menu)
                        InteractionAssert(!inputs.Any(input =>
                            input.GetType().GetProperty("Kind", InteractionMembers)!.GetValue(input)!
                                .ToString() is "ButtonDown" or "ButtonUp"),
                            $"{route.Name}/{layout}: opening the menu must not forward a mouse button to the phone");
                    menu.IsOpen = false;
                    DrainDispatcher();
                    checks++;
                }
            }
            // Restore normal cursor negotiation before native window transitions.
            controlEnabled = touchEnabled = false;
        }
        type.GetMethod("ToggleFullScreen", InteractionMembers)!.Invoke(preview, null);
        settings.BluetoothHomeShortcutVirtualKey = previousHomeKey;
        settings.BluetoothHomeShortcutModifiers = previousHomeModifiers;
        Console.WriteLine($"Preview context menu: {checks} routing checks passed across touch, Bluetooth and view-only modes.");
    }

    private static void TestUnfixTouchControlWindow()
    {
        var type = typeof(Windows.NativePreviewWindow);
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var parameters = constructor.GetParameters();
        foreach (var mode in new[] { "wired", "wireless", "absolute-bluetooth" })
        {
            var absolute = mode == "absolute-bluetooth";
            var values = parameters.Select(p => p.DefaultValue).ToArray();
            object[] required = [390u, 844u, "Unfix touch regression", (Func<nint, bool>)(_ => true),
                (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
            Array.Copy(required, values, required.Length);
            void Set(string name, object value) => values[Array.FindIndex(parameters, p => p.Name == name)] = value;
            var enabled = false;
            var pointers = new List<Controls.PreviewPointerEventArgs>();
            var keys = new List<Controls.PreviewKeyboardEventArgs>();
            Set("isUsbControlEnabled", (Func<bool>)(() => !absolute && enabled));
            Set("isReverseControlEnabled", (Func<nint, bool>)(_ => mode != "wired" && enabled));
            Set("pointerInput", (Action<Controls.PreviewPointerEventArgs>)pointers.Add);
            Set("keyboardInput", (Action<Controls.PreviewKeyboardEventArgs>)keys.Add);
            using var preview = (Windows.NativePreviewWindow)constructor.Invoke(values);
            preview.BluetoothWindowMouseEnabled = absolute;
            var altHeld = false;
            preview.ReadAltKeyFromHook = () => altHeld;
            SetKeyboardField(preview, "_inputForegroundWindow", (Func<nint>)(() => preview.Handle));
            nint Message(int message, nint point = 0) =>
                (nint)KeyboardCall(preview, "WindowProcedure", preview.Handle, message, (nint)0, point, false)!;
            enabled = true;
            var rectArgs = new object?[] { preview.Handle, null };
            type.GetMethod("GetWindowRect", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, rectArgs);
            var rect = rectArgs[1]!;
            var left = (int)KeyboardField(rect, "Left");
            var top = (int)KeyboardField(rect, "Top");
            var right = (int)KeyboardField(rect, "Right") - 2;
            var x = (left + right) / 2;
            var y = (top + (int)KeyboardField(rect, "Bottom")) / 2;
            static nint Point(int x, int y) => (nint)((y << 16) | (x & 0xffff));
            InteractionAssert(Message(0x84, Point(x, y)) == 1 && preview.AllowsControlInput,
                "a newly opened preview must admit an existing control route without a fixation request");
            Message(0x201); Message(0x202);
            InteractionAssert(pointers.Any(p => p.Kind == Controls.PreviewPointerKind.ButtonDown),
                "a newly opened preview must forward a click in its interior");
            InteractionAssert(Message(0x84, Point(x, top + 2)) == (absolute ? 2 : 1) &&
                Message(0x84, Point(right, y)) == 11 && Message(0x84, Point(left + 2, top + 2)) == (absolute ? 13 : 1),
                $"{mode}: touch previews must admit top-edge taps and absolute Bluetooth must retain its caption and resize corner.");
            altHeld = true;
            InteractionAssert(Message(0x84, Point(x, top + 2)) == 2 && Message(0x84, Point(left + 2, top + 2)) == 13,
                $"{mode}: Alt must restore the caption and resize corner.");
            altHeld = false;
            Message(0x84, Point(x, y));
            object[] cursor = [preview.Handle, 0x20, preview.Handle, (nint)11, false];
            type.GetMethod("WindowProcedure", InteractionMembers)!.Invoke(preview, cursor);
            InteractionAssert(!(bool)cursor[4], "touch control must leave the resize cursor to Windows");
            if (absolute) preview.PrepareForBluetoothControl();
            else
            {
                preview.PrepareForUsbControl();
                if (!(bool)KeyboardField(preview, "_freezeFixedBounds")) preview.ToggleFixedWindow();
            }
            Message(0x231);
            pointers.Clear(); keys.Clear();
            Message(0x201);
            InteractionAssert(!preview.AllowsControlInput && pointers.Count == 0 && keys.Count == 0,
                "The native move/resize loop must not forward phone input.");
            Message(0x232);
            Message(0x201);
            InteractionAssert(pointers.Any(p => p.Kind == Controls.PreviewPointerKind.ButtonDown),
                "fixed touch window must forward the initial press");
            if (absolute)
            {
                foreach (var side in new[] { 1, 2 })
                {
                    var beforeSide = pointers.Count;
                    KeyboardCall(preview, "WindowProcedure", preview.Handle, 0x020B,
                        (nint)(side << 16), (nint)0, false);
                    InteractionAssert(InteractionGetCapture() != preview.Handle,
                        "absolute Bluetooth side buttons must leave Windows capture free during a left drag");
                    KeyboardCall(preview, "WindowProcedure", preview.Handle, 0x020C,
                        (nint)(side << 16), (nint)0, false);
                    InteractionAssert(pointers.Skip(beforeSide).All(p => p.Kind != Controls.PreviewPointerKind.Reset),
                        "releasing a side button must not reset an active absolute Bluetooth drag");
                }
            }
            KeyboardCall(preview, "ToggleFixedWindow");
            InteractionAssert(preview.AllowsControlInput == !absolute &&
                pointers.Any(p => p.Kind == Controls.PreviewPointerKind.Reset) &&
                keys.Any(k => k.Kind == Controls.PreviewKeyboardKind.Reset) &&
                (byte)KeyboardField(preview, "_capturedMouseButtons") == 0,
                "Unfix must release held inputs and pause only absolute Bluetooth.");
            InteractionAssert(Message(0x84, Point(x, y)) == (absolute ? 2 : 1),
                "Unfixed USB/Wi-Fi should admit touch, absolute Bluetooth should allow dragging.");
            altHeld = true;
            InteractionAssert(Message(0x84, Point(x, y)) == 2, "Alt must allow moving the unfixed preview.");
            altHeld = false;
            Message(0x84, Point(x, y));
            InteractionAssert(Message(0x84, Point(right, y)) == 11,
                "unfix must restore edge resizing while transport stays enabled");
            pointers.Clear(); keys.Clear();
            foreach (var message in new[] { 0x200, 0x201, 0x202, 0x20a, 0x100, 0x101 }) Message(message);
            InteractionAssert(absolute ? pointers.Count == 0 && keys.Count == 0 :
                pointers.Any(p => p.Kind == Controls.PreviewPointerKind.ButtonDown) &&
                pointers.Any(p => p.Kind == Controls.PreviewPointerKind.ButtonUp),
                "Unfixed USB/Wi-Fi lost fresh input or absolute Bluetooth continued forwarding.");
            KeyboardCall(preview, "ToggleFullScreen");
            Message(0x201);
            pointers.Clear(); keys.Clear();
            KeyboardCall(preview, "ToggleFullScreen");
            InteractionAssert(pointers.Any(p => p.Kind == Controls.PreviewPointerKind.Reset) &&
                keys.Any(k => k.Kind == Controls.PreviewKeyboardKind.Reset) &&
                (byte)KeyboardField(preview, "_capturedMouseButtons") == 0,
                "returning from fullscreen to an unfixed window must release held inputs");
            pointers.Clear(); keys.Clear();
            KeyboardCall(preview, "ToggleFixedWindow");
            Message(0x201); Message(0x202);
            InteractionAssert(preview.AllowsControlInput && pointers.Count == 2,
                "fixing again must restore fresh touch input");
            enabled = false;
        }
        Console.WriteLine("PASS unfix wired/wireless/absolute Bluetooth: drag/resize restored, held inputs reset, touch forwarding preserved, full-screen exit and refix resume correctly.");
    }

    private static void TestUnfixMappingAdmission(App app, bool absolute = false)
    {
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var vm = (ViewModels.MainViewModel)KeyboardField(main, "_viewModel");
        var manager = (Services.MultiDevicePreviewManager)KeyboardField(main, "_secondaryMirrors");
        var windows = (System.Collections.IDictionary)KeyboardField(manager, "_windows");
        var deviceCtor = typeof(Models.DeviceViewModel).GetConstructors(KeyboardTestMembers).Single();
        var device = (Models.DeviceViewModel)deviceCtor.Invoke(["unfix-mapping-phone", "Test phone", "iPhone13,2", "18.0", "USB", "",
            Enum.Parse(deviceCtor.GetParameters()[6].ParameterType, "Ready")]);
        SetKeyboardField(vm, "_selectedDevice", device);
        var ctor = typeof(Windows.NativePreviewWindow).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var parameters = ctor.GetParameters();
        var values = parameters.Select(p => p.DefaultValue).ToArray();
        object[] required = [390u, 844u, "Unfix mapping admission", (Func<nint, bool>)(_ => true),
            (Action<nint>)(_ => { }), (Func<nint, bool>)(_ => true), 0UL, 0d, 1d];
        Array.Copy(required, values, required.Length);
        values[Array.FindIndex(parameters, p => p.Name == "pointerInput")] = (Action<Controls.PreviewPointerEventArgs>)(_ => { });
        values[Array.FindIndex(parameters, p => p.Name == "isUsbControlEnabled")] = (Func<bool>)(() => !absolute);
        values[Array.FindIndex(parameters, p => p.Name == "isReverseControlEnabled")] = (Func<nint, bool>)(_ => absolute);
        using var preview = (Windows.NativePreviewWindow)ctor.Invoke(values);
        preview.BluetoothWindowMouseEnabled = absolute;
        windows[device.Udid] = preview;
        SetKeyboardField(main, "_keyboardForegroundWindow", (Func<nint>)(() => preview.Handle));
        try
        {
            if (absolute) manager.PrepareBluetoothControlWindow(device.Udid);
            else
            {
                preview.PrepareForUsbControl();
                if (!(bool)KeyboardField(preview, "_freezeFixedBounds")) preview.ToggleFixedWindow();
            }
            InteractionAssert((bool)KeyboardCall(main, "MappingFocusAllows")!, "fixed independent window must admit key mappings");
            KeyboardCall(preview, "ToggleFixedWindow");
            InteractionAssert((bool)KeyboardCall(main, "MappingFocusAllows")! == !absolute, "Unfix should pause mappings only for absolute Bluetooth.");
            KeyboardCall(preview, "ToggleFullScreen");
            InteractionAssert((bool)KeyboardCall(main, "MappingFocusAllows")!, "fullscreen must admit mappings on the control surface");
            KeyboardCall(preview, "ToggleFullScreen");
            InteractionAssert((bool)KeyboardCall(main, "MappingFocusAllows")! == !absolute, "Leaving fullscreen must restore the prior mapping policy.");
            KeyboardCall(preview, "ToggleFixedWindow");
            InteractionAssert((bool)KeyboardCall(main, "MappingFocusAllows")!, "refix must restore mapping admission");
            Console.WriteLine("PASS unfix key mappings: unfixed touch remains active, absolute Bluetooth resumes on refix/fullscreen.");
        }
        finally
        {
            windows.Remove(device.Udid);
            CloseWorkspaceTestWindow(main);
        }
    }
}
