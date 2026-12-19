using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestFingerShortcuts(MainWindow window,
        Dictionary<BluetoothShortcutAction, KeyboardShortcut> bindings, MemoryStream packets,
        nint hwnd, int x, int y, string context)
    {
        var router = (KeyboardInputRouter)KeyboardField(window, "_keyboardRouter");
        bindings[BluetoothShortcutAction.TwoFingerTouch] = KeyboardShortcut.DefaultFor(BluetoothShortcutAction.TwoFingerTouch);
        bindings[BluetoothShortcutAction.ThreeFingerTouch] = KeyboardShortcut.TouchShortcut(KeyboardShortcut.Control);
        KeyboardCall(window, "ConfigureKeyboardShortcuts", bindings);
        AwaitMapping((Task)KeyboardField(window, "_keyboardHandoff"));
        var position = (nint)((y << 16) | x);
        // The first click can focus the preview and reset the keyboard router.
        // Only WM_LBUTTONDOWN still carries Shift in that case.
        packets.SetLength(0);
        PreviewStyleSendMessage(hwnd, 0x0201, 5, position);
        PreviewStyleSendMessage(hwnd, 0x0202, 0, position);
        AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
        var tap = ReadPreviewTouchPackets(packets).GroupBy(p => p.Id).ToArray();
        InteractionAssert(tap.Length == 2 && tap.All(group =>
            group.Select(p => p.Action).SequenceEqual(new[] { "down", "up" })),
            $"{context}: Shift in the mouse message alone must produce a two-finger tap.");
        foreach (var (count, vk) in new[] { (2, 0xA0), (3, 0xA2) })
        {
            packets.SetLength(0);
            var modifier = new MappedKey(vk, 0, false);
            KeyboardPressRoute Resolve(MappedKey key, bool chord) =>
                throw new InvalidOperationException($"{context}: touch shortcut leaked its modifier.");
            router.RouteEvent(modifier, true, Resolve, (_, _) => { });
            PreviewStyleSendMessage(hwnd, 0x0201, count == 2 ? 5 : 9, position);
            router.RouteEvent(modifier, false, Resolve, (_, _) => { });
            PreviewStyleSendMessage(hwnd, 0x0200, 1, position + (10 << 16));
            PreviewStyleSendMessage(hwnd, 0x0202, 0, position + (10 << 16));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            var touches = ReadPreviewTouchPackets(packets);
            var groups = touches.GroupBy(p => p.Id).ToArray();
            InteractionAssert(groups.Length == count && groups.All(group =>
                group.Select(p => p.Action).SequenceEqual(new[] { "down", "move", "up" }) &&
                group.Last().Y > group.First().Y) &&
                touches.Take(count).Select(p => p.X).Distinct().Count() == count &&
                ReadShortcutPackets(packets).All(packet => packet.GetProperty("points").GetArrayLength() == count),
                $"{context}: {count}-finger drag changed identity after modifier release. {string.Join(", ", touches)}");
        }
        bindings[BluetoothShortcutAction.TwoFingerTouch] = bindings[BluetoothShortcutAction.ThreeFingerTouch] = KeyboardShortcut.Unbound;
        Console.WriteLine($"PASS {context}: grouped two/three-finger drags and early modifier release.");
    }

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowInputPreview(nint hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint InputForeground();

    private static void TestBackgroundInput(MainWindow window, NativePreviewWindow preview, DeviceViewModel device,
        MemoryStream packets, int x, int y, string context)
    {
        var vm = (MainViewModel)KeyboardField(window, "_viewModel");
        var manager = KeyboardField(window, "_secondaryMirrors");
        var windows = (Dictionary<string, NativePreviewWindow>)KeyboardField(manager, "_windows");
        var app = (App)Application.Current;
        var previous = app.UpdateSettings.BackgroundPreviewInput;
        var handle = preview.Handle;
        var position = (nint)((y << 16) | x);
        void Down() => PreviewStyleSendMessage(handle, 0x0201, 1, position);
        void Up() => PreviewStyleSendMessage(handle, 0x0202, 0, position);
        void Click() { Down(); Up(); }
        windows.Add(device.Udid, preview);
        try
        {
            KeyboardCall(window, "ConfigureIndependentAltWindowMove", preview);
            SetKeyboardField(preview, "_inputForegroundWindow", (Func<nint>)(() => 0));
            SetKeyboardField(window, "_keyboardForegroundWindow", (Func<nint>)(() => 0));
            app.UpdateSettings.BackgroundPreviewInput = false;
            ShowInputPreview(handle, 4); // SW_SHOWNOACTIVATE
            var foreground = InputForeground();
            packets.SetLength(0);
            Click();
            InteractionAssert(packets.Length == 0, "Background clicks must be opt-in.");
            app.UpdateSettings.BackgroundPreviewInput = true;
            Down();
            PreviewStyleSendMessage(handle, 0x0200, 1, position + (10 << 16));
            Up();
            var points = ReadPreviewTouchPackets(packets);
            InteractionAssert(points.Select(p => p.Action).SequenceEqual(new[] { "down", "move", "up" }) &&
                points.Select(p => p.Id).Distinct().Count() == 1 && foreground == InputForeground(),
                $"{context}: background drag lost an event or stole focus. {string.Join(", ", points)}");
            packets.SetLength(0);
            Down();
            vm.BackgroundPreviewInput = false;
            Up();
            InteractionAssert(ReadPreviewTouchPackets(packets).Select(p => p.Action).SequenceEqual(new[] { "down", "up" }),
                $"{context}: disabling background input must lift the active contact.");
            packets.SetLength(0);
            app.UpdateSettings.BackgroundPreviewInput = true;
            SetKeyboardField(preview, "<IsClickThrough>k__BackingField", true);
            Click();
            SetKeyboardField(preview, "<IsClickThrough>k__BackingField", false);
            ShowInputPreview(handle, 7); // SW_SHOWMINNOACTIVE
            Click();
            ShowInputPreview(handle, 0);
            Click();
            InteractionAssert(packets.Length == 0, "Hidden, minimized or click-through windows accepted clicks.");
            Console.WriteLine($"PASS {context}: background opt-in, no activation, drag, disable, hidden and click-through.");
        }
        finally
        {
            app.UpdateSettings.BackgroundPreviewInput = previous;
            windows.Remove(device.Udid);
            SetKeyboardField(preview, "_inputForegroundWindow", (Func<nint>)(() => handle));
            SetKeyboardField(window, "_keyboardForegroundWindow", (Func<nint>)(() => handle));
        }
    }
}
