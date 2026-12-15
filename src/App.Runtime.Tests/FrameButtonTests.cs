using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void VerifyFrameButtons(DeviceFrameProfile frame)
    {
        var keys = frame.Buttons.Select(b => b.Key).ToArray();
        InteractionAssert(keys.Distinct().Count() == keys.Length &&
            (keys.Length == 0 && frame.Id.StartsWith("ipad") ||
             keys.Contains(FrameKey.LockScreen) && keys.Contains(FrameKey.VolumeDown) && keys.Contains(FrameKey.VolumeUp)),
            $"Unexpected frame keys on {frame.Id}: {string.Join(',', keys)}");
        foreach (var turns in Enumerable.Range(0, 8))
        {
            var outer = PhoneFrameGeometry.ArtworkBounds(frame, turns, 940, 870);
            Point Center(Rect rect)
            {
                double u = (rect.X + rect.Width / 2) / frame.FrameWidth, v = (rect.Y + rect.Height / 2) / frame.FrameHeight;
                for (int i = 0; i < turns; ++i) (u, v) = (1 - v, u);
                return new Point(outer.X + u * outer.Width, outer.Y + v * outer.Height);
            }
            foreach (var button in frame.Buttons)
            {
                var point = Center(button.Bounds);
                var expected = button.Key;
                if ((frame.Id.StartsWith("ipad") || frame.Id.StartsWith("iphone-duo")) &&
                    button.Key is FrameKey.VolumeUp or FrameKey.VolumeDown)
                {
                    var other = Center(frame.Buttons.Single(b => b.Key != button.Key &&
                        b.Key is FrameKey.VolumeUp or FrameKey.VolumeDown).Bounds);
                    bool horizontal = Math.Abs(point.X - other.X) > Math.Abs(point.Y - other.Y);
                    bool louder = horizontal ? point.X > other.X : point.Y < other.Y;
                    expected = louder ? FrameKey.VolumeUp : FrameKey.VolumeDown;
                }
                var hit = FrameButtonGeometry.Hit(frame, turns, 940, 870, point.X, point.Y, 1.5);
                InteractionAssert(hit?.Key == expected, $"{frame.Id} rotation {turns}: expected {expected}, got {hit?.Key}.");
                if (frame.Id.StartsWith("ipad"))
                {
                    InteractionAssert(hit?.DeviceKey == button.Key, $"{frame.Id}: physical key drifted at {turns}.");
                    var manual = FrameButtonGeometry.Hit(frame, turns, 940, 870, point.X, point.Y, 1.5, turns & 3);
                    InteractionAssert(manual?.Key == expected && manual?.DeviceKey == expected,
                        $"{frame.Id}: rotating only the window must leave iPadOS in portrait.");
                }
                if (hit?.Edge == FrameEdge.Left && point.X >= 5)
                    InteractionAssert(FrameButtonGeometry.Hit(frame, turns, 940, 870, point.X - 5, point.Y, 1.5)?.Key == expected,
                        "The left edge must be reachable slightly outside the key.");
            }
        }
    }

    private static void VerifyFrameResize(DeviceFrameProfile phone)
    {
        var touches = new List<PreviewPointerEventArgs>();
        using var preview = CreateIndependentReviewPreview(usbControl: true, pointerInput: touches.Add);
        KeyboardCall(preview, "ShowInitially");
        var hwnd = preview.Handle;
        SetKeyboardField(preview, "_inputForegroundWindow", (Func<nint>)(() => hwnd));
        var input = preview.FrameButtons;
        input.GetFrame = () => (phone, 0);
        int clicks = 0;
        bool available = true;
        input.CaptureAction = button => available && button.Key == FrameKey.VolumeUp ? () => clicks++ : null;
        InteractionAssert(ScreenTextFeedbackWindow.TryReadPreviewBounds(hwnd, null, out var client), "No independent window.");
        var outer = PhoneFrameGeometry.ArtworkBounds(phone, 0, (int)client.Width, (int)client.Height);
        var r = phone.Buttons.Single(b => b.Key == FrameKey.VolumeUp).Bounds;
        int y = (int)(outer.Top + (r.Top + r.Height / 2) * outer.Height / phone.FrameHeight);
        nint At(int x, int row) => (((int)client.Top + row) << 16) | (((int)client.Left + x) & 0xffff);
        nint Hit(int row) => MappingSendMessage(hwnd, 0x84, 0, At(1, row));
        InteractionAssert(Hit(y) == 1 && Hit((int)client.Height / 2) == 10, "Frame key must preserve adjacent HTLEFT.");
        available = false;
        InteractionAssert(Hit(y) == 10, "Inactive key did not restore edge resizing.");
        available = true;
        var down = (y << 16) | 1;
        touches.Clear();
        MappingSendMessage(hwnd, 0x201, 1, down);
        MappingSendMessage(hwnd, 0x202, 0, down);
        InteractionAssert(clicks == 1 && touches.Count == 0, "A frame click leaked as a screen touch.");

        nint resize = 0;
        nint Intercept(nint window, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0xA1) { resize = wParam; handled = true; }
            return 0;
        }
        var source = HwndSource.FromHwnd(hwnd)!;
        source.AddHook(Intercept);
        try
        {
            MappingSendMessage(hwnd, 0x201, 1, down);
            MappingSendMessage(hwnd, 0x200, 1, down + 45);
            InteractionAssert(resize == 10 && clicks == 1, "Dragging a key must return the original edge to Windows.");
        }
        finally { source.RemoveHook(Intercept); }
    }

    private static void VerifyFrameHintPlacement()
    {
        // A secondary display left of the primary, with reserved taskbar space.
        var work = new Rect(-1920, 40, 1920, 1000);
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        foreach (var edge in Enum.GetValues<FrameEdge>())
        {
            var size = new Size(Math.Ceiling(139 * scale), Math.Ceiling(48 * scale));
            bool horizontal = edge is FrameEdge.Top or FrameEdge.Bottom;
            foreach (double free in new[] { 0, 3 * scale, 150 * scale })
            {
                var key = new Rect(-960, 500, 5, 5);
                double space = free == 0 ? 1 : free + (horizontal ? size.Height : size.Width);
                switch (edge)
                {
                    case FrameEdge.Left: key.X = work.Left + space; break;
                    case FrameEdge.Right: key.X = work.Right - space - key.Width; break;
                    case FrameEdge.Top: key.Y = work.Top + space; break;
                    case FrameEdge.Bottom: key.Y = work.Bottom - space - key.Height; break;
                }
                if (horizontal) key.X = work.Left + 1;
                else key.Y = work.Bottom - 6;
                var (position, outside) = FrameButtonHint.Place(key, edge, size, work, scale);
                var rect = new Rect(position, size);
                bool onOutside = edge switch
                {
                    FrameEdge.Left => rect.Right < key.Left,
                    FrameEdge.Right => rect.Left > key.Right,
                    FrameEdge.Top => rect.Bottom < key.Top,
                    _ => rect.Top > key.Bottom,
                };
                InteractionAssert(work.Contains(rect) && !rect.IntersectsWith(key) && outside == onOutside &&
                    outside == (free > 0), $"Hint misplaced at {edge}, {scale}x, free {free}: {rect}.");
            }
        }
    }

    private static int RunFrameButtonTests(string output)
    {
        Directory.CreateDirectory(output);
        var app = new App { IsUiPreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        LocalizationService.Initialize("zh-CN");
        VerifyFrameHintPlacement();
        var phone = DeviceFrameCatalog.Find("iPhone13,1")!;
        foreach (var frame in DeviceFrameCatalog.AllProfiles) VerifyFrameButtons(frame);
        var pad = DeviceFrameCatalog.AllProfiles.Single(f => f.Id == "ipad-pro-11-inch");
        InteractionAssert(FrameButtonGeometry.Hit(pad, 3, 2583, 1863, 1, 201, 1)?.Key == FrameKey.LockScreen &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, -4, 201, 1)?.Key == FrameKey.LockScreen &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, -10, 201, 1) is null &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, 260, 2, 1)?.Key == FrameKey.VolumeDown &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, 324, 2, 1) is null &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, 380, 2, 1)?.Key == FrameKey.VolumeUp &&
            FrameButtonGeometry.Hit(pad, 3, 2583, 1863, 200, 201, 1) is null,
            "Landscape iPad: left lock, two separated top keys and untouched screen.");
        var main = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        try
        {
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                ThemeService.Apply(theme);
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var edge in Enum.GetValues<FrameEdge>())
                    row.Children.Add(FrameButtonHint.CreateCard((FrameKey)edge, edge));
                row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                row.Arrange(new Rect(row.DesiredSize));
                row.UpdateLayout();
                SavePreviewVisual(row, Path.Combine(output, $"buttons-{theme}.png"));
            }

            var hwnd = new WindowInteropHelper(main).Handle;
            InteractionAssert(ScreenTextFeedbackWindow.TryReadPreviewBounds(hwnd, null, out var client), "Missing preview bounds.");
            using (var hint = new FrameButtonHint(hwnd, client, new(FrameKey.LockScreen, FrameEdge.Left,
                new Rect(client.Width / 2, client.Height / 2, 4, 42))))
            {
                DrainDispatcher();
                var source = (HwndSource)KeyboardField(hint, "_source");
                InteractionAssert(UnfixGetWindowRect(source.Handle, out var bounds) &&
                    bounds.Right <= client.Left + client.Width / 2 && bounds.Right - bounds.Left > 60 &&
                    bounds.Bottom - bounds.Top > 30, "The native popup must appear outside the left key at its measured size.");
                hint.Press(true);
                DrainDispatcher();
                hint.Press(false);
            }
            var outer = PhoneFrameGeometry.ArtworkBounds(phone, 0, (int)client.Width, (int)client.Height);
            var r = phone.Buttons.Single(b => b.Key == FrameKey.VolumeUp).Bounds;
            int x = (int)(outer.Left + (r.Left + r.Width / 2) * outer.Width / phone.FrameWidth);
            int y = (int)(outer.Top + (r.Top + r.Height / 2) * outer.Height / phone.FrameHeight);
            int clicks = 0;
            bool enabled = true;
            var input = new FrameButtonInput
            {
                GetFrame = () => (phone, 0),
                CaptureAction = button => enabled && button.Key == FrameKey.VolumeUp ? () => clicks++ : null,
            };
            bool Mouse(int message, int offset = 0, int flags = 0)
            {
                bool handled = false;
                return input.Handle(hwnd, message, flags, (x + offset) | (y << 16), ref handled);
            }
            InteractionAssert(Mouse(0x200) && clicks == 0 && Mouse(0x201) && clicks == 0 &&
                Mouse(0x202) && clicks == 1, "Hover/down must be silent, release sends once.");
            Mouse(0x201); Mouse(0x200, 40, 1); Mouse(0x202);
            Mouse(0x201); Mouse(0x8); Mouse(0x202);
            Mouse(0x201); enabled = false; Mouse(0x202);
            InteractionAssert(!Mouse(0x201) && clicks == 1, "Drag, focus loss and disabled control must suppress clicks.");
            input.Cancel();

            VerifyFrameResize(phone);
            var events = new List<(ushort Code, string State)>();
            var route = new DirectKeyboardRoute("frame-fixture", "WiredDirect", new object(), 1, () => true,
                (_, _, _) => throw new InvalidOperationException("Button generated a keyboard report."),
                (_, code, state, guard) => { if (guard?.Invoke() != false) events.Add((code, state)); return Task.CompletedTask; });
            foreach (var button in phone.Buttons)
            {
                events.Clear();
                var code = button.Key switch
                {
                    FrameKey.Mute => CoreDeviceTouchProtocol.IndigoMute,
                    FrameKey.VolumeUp => CoreDeviceTouchProtocol.IndigoVolumeUp,
                    FrameKey.VolumeDown => CoreDeviceTouchProtocol.IndigoVolumeDown,
                    _ => CoreDeviceTouchProtocol.IndigoLock,
                };
                foreach (var allowed in new[] { false, true })
                {
                    WaitShortcutTask((Task)KeyboardCall(main, "SendFrameButtonAsync", button, route, (Func<bool>)(() => allowed))!);
                    InteractionAssert(allowed ? events.SequenceEqual([(code, "down"), (code, "up")]) : events.Count == 0,
                        $"Unexpected {button.Key} sequence.");
                }
            }

            // Air 5, lock button on the left. Right (+) is the second
            // physical key. Indigo's first key would lower volume here.
            var vm = (ViewModels.MainViewModel)KeyboardField(main, "_viewModel");
            ((HashSet<string>)KeyboardField(main, "_deviceProfileGuidanceShown")).Add(route.Target);
            vm.Devices.Add(Models.DeviceViewModel.FromNative(
                new Interop.NativeDeviceInfo { Udid = route.Target, ProductType = "iPad13,16" }, DeviceAppearance.Unknown));
            var air = DeviceFrameCatalog.Find("iPad13,16")!;
            foreach (var (column, hint, usage) in new[] { (285, FrameKey.VolumeDown, 0xE9), (411, FrameKey.VolumeUp, 0xEA) })
            {
                var hit = FrameButtonGeometry.Hit(air, 3, 2640, 1920, column, 27, 1)!.Value;
                var rotated = FrameButtonGeometry.Hit(air, 3, 2640, 1920, column, 27, 1, windowTurns: 2)!.Value;
                InteractionAssert(rotated.Key == hint && rotated.DeviceKey == hint,
                    "An opposite landscape device with a half-turned window needs no compensation.");
                InteractionAssert(hit.Key == hint && hit.KeyForTransport("BluetoothDirect", "iPad13,16") == hint &&
                    hit.KeyForTransport("WiredDirect", "iPad13,1") == hint &&
                    hit.KeyForTransport("WiredDirect", "iPad13,4") == hint &&
                    hit.KeyForTransport("WiredDirect", "iPad14,3") != hint,
                    "Keep Bluetooth and fixed-position iPads separate from dynamic iPads sharing the same artwork.");
                foreach (var transport in new[] { "WiredDirect", "WirelessDirect" })
                {
                    events.Clear();
                    WaitShortcutTask((Task)KeyboardCall(main, "SendFrameButtonAsync", hit,
                        route with { Transport = transport }, (Func<bool>)(() => true))!);
                    InteractionAssert(events.SequenceEqual([((ushort)usage, "down"), ((ushort)usage, "up")]),
                        $"Air 5 {transport} {hint} must pulse physical usage {usage:X} once.");
                }
            }
        }
        finally { main.Close(); }
        Console.WriteLine("PASS outside/inside hint placement, frame keys, rotated hit areas, down/up pulses, hover, drag and cancellation.");
        return 0;
    }
}
