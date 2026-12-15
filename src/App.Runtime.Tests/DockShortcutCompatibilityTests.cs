using System.IO;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestDockShortcutCompatibility(MainWindow main, DeviceViewModel device,
        MemoryStream packets, Action<int, bool> key, Action finish)
    {
        var bindings = (Dictionary<BluetoothShortcutAction, KeyboardShortcut>)KeyboardField(main, "_bluetoothShortcuts");
        var previous = bindings[BluetoothShortcutAction.Dock];
        var product = device.ProductType;
        var vm = KeyboardField(main, "_viewModel");
        var router = (KeyboardInputRouter)KeyboardField(main, "_keyboardRouter");
        var capture = ((DeviceSessionManager)KeyboardField(vm, "_sessions")).Get(device.Udid)!;
        var originalGeometry = capture.SourceGeometry;
        void PressDock()
        {
            packets.SetLength(0);
            key(0x77, true);
            key(0x77, false);
            finish();
        }
        try
        {
            bindings[BluetoothShortcutAction.Dock] = new(0, 0x77);
            KeyboardCall(main, "ConfigureKeyboardShortcuts", bindings);
            capture.SourceGeometry = (1640, 2360);
            foreach (var model in new[] { "iPhone15,2", "iPhone19,4", "iPod9,1", "" })
            {
                SetKeyboardField(device, "_productType", model);
                MappingAssert(router.Shortcuts.Match(0x77, 0)?.Name == "IgnoreUnsupportedShortcut",
                    $"{model}: the Dock binding must be inert before dispatch.");
                PressDock();
                MappingAssert(packets.Length == 0, $"{model}: unsupported Dock leaked input.");
            }
            SetKeyboardField(device, "_productType", "iPad13,16");
            MappingAssert(router.Shortcuts.Match(0x77, 0)?.Name == nameof(BluetoothShortcutAction.Dock),
                "Returning to an iPad must restore Dock without rebinding.");
            capture.SourceGeometry = (2360, 2360);
            PressDock();
            MappingAssert(packets.Length == 0, "Dock must wait for a known iPad orientation.");
            foreach (var size in new[] { (1640u, 2360u), (2360u, 1640u) })
            {
                capture.SourceGeometry = size;
                PressDock();
                var touches = ReadPreviewTouchPackets(packets);
                var ui = touches.Select(p => size.Item1 > size.Item2
                    ? (X: p.Y, Y: 1 - p.X) : (X: p.X, Y: p.Y)).ToArray();
                MappingAssert(touches.Length >= 4 && touches[0].Action == "down" && touches[^1].Action == "up" &&
                    touches[1..^1].All(p => p.Action == "move") && touches.All(p => p.Id == touches[0].Id) &&
                    ui.All(p => Math.Abs(p.X - .5) < .001) && ui[0].Y > .995 && ui[^1].Y is > .83 and < .96 &&
                    ui.Zip(ui.Skip(1)).All(pair => pair.First.Y >= pair.Second.Y) &&
                    ReadShortcutPackets(packets).All(f => f.GetProperty("points")[0].GetProperty("edgeSwipe").GetBoolean()),
                    $"Dock must use one short bottom-edge swipe without typing or going Home at {size}.");
            }
            packets.SetLength(0);
            var pending = (Task)KeyboardCall(main, "SendConfiguredSystemShortcutAsync", BluetoothShortcutAction.Dock)!;
            capture.SourceGeometry = (1640, 2360);
            WaitShortcutTask(pending);
            var cancelled = ReadPreviewTouchPackets(packets);
            MappingAssert(cancelled.Length == 2 && cancelled[0].Action == "down" && cancelled[1].Action == "up" &&
                cancelled[0].Id == cancelled[1].Id, "Rotating during Dock must release the original touch.");
        }
        finally
        {
            capture.SourceGeometry = originalGeometry;
            SetKeyboardField(device, "_productType", product);
            bindings[BluetoothShortcutAction.Dock] = previous;
            KeyboardCall(main, "ConfigureKeyboardShortcuts", bindings);
        }
        Console.WriteLine("PASS Dock: iPad short swipe in both orientations, rotation cleanup and non-iPad isolation.");
    }
}
