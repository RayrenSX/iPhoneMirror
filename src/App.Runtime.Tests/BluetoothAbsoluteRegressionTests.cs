using System.IO;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Controls;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Updater;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestBluetoothWindowMenus(IPhoneMirror.App.Windows.NativePreviewWindow shell)
    {
        var menu = (System.Windows.Controls.ContextMenu)KeyboardField(shell, "_contextMenu");
        var forwarded = new List<PreviewPointerEventArgs>();
        var pointer = KeyboardField(shell, "_pointerInput");
        var foreground = KeyboardField(shell, "_inputForegroundWindow");
        var wasFixed = (bool)KeyboardField(shell, "_isFixed");
        if (!wasFixed) KeyboardCall(shell, "ToggleFixedWindow");
        SetKeyboardField(shell, "_inputForegroundWindow", (Func<nint>)(() => shell.Handle));
        SetKeyboardField(shell, "_pointerInput", (Action<PreviewPointerEventArgs>)(e => forwarded.Add(e)));
        var position = (nint)((150 << 16) | 75);
        void Message(int message) => KeyboardCall(shell, "WindowProcedure", shell.Handle, message, (nint)0, position, false);
        try
        {
            foreach (var absolute in new[] { false, true, false })
            {
                shell.BluetoothWindowMouseEnabled = absolute;
                forwarded.Clear();
                Message(0x0204); Message(0x0205); Message(0x007B);
                MappingAssert(menu.IsOpen == absolute &&
                    forwarded.Count(e => e.Button == 2) == (absolute ? 0 : 2),
                    "Independent right-click must open the menu only in absolute mode, and otherwise forward the Bluetooth button.");
                menu.IsOpen = false;
                forwarded.Clear();
                Message(0x0206); Message(0x0205); Message(0x007B);
                MappingAssert(menu.IsOpen == absolute && forwarded.Count(e => e.Button == 2) == (absolute ? 0 : 2),
                    "Double right-click bypassed the experimental-mode menu policy.");
                menu.IsOpen = false;
                forwarded.Clear();
                Message(0x0207); Message(0x0208);
                MappingAssert(forwarded.Count(e => e.Button == 4) == 2,
                    "Changing the menu policy lost the middle-button shortcut ingress.");
            }
            shell.BluetoothWindowMouseEnabled = true;
            forwarded.Clear();
            Message(0x0203);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            MappingAssert((bool)KeyboardField(shell, "_isFullScreen") && forwarded.All(e => e.Kind != PreviewPointerKind.ButtonDown),
                "Absolute Bluetooth double-click should enter full screen like wired/wireless, without forwarding a second device press.");
            Message(0x0203);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
            MappingAssert(!(bool)KeyboardField(shell, "_isFullScreen"), "Double-click did not leave full screen.");
        }
        finally
        {
            shell.BluetoothWindowMouseEnabled = false;
            if (!wasFixed) KeyboardCall(shell, "ToggleFixedWindow");
            menu.IsOpen = false;
            SetKeyboardField(shell, "_pointerInput", pointer);
            SetKeyboardField(shell, "_inputForegroundWindow", foreground);
        }
        Console.WriteLine("PASS independent Bluetooth menus: absolute right-click menu, relative right-click forwarding, middle-button ingress and live mode changes.");
    }

    private static void TestBluetoothToolbarStop(MainWindow main, MainViewModel vm)
    {
        var button = (System.Windows.Controls.Button)main.FindName("BluetoothControlButton");
        KeyboardCall(vm, "NotifyBluetoothControlStateChanged");
        AdvanceDispatcher(TimeSpan.FromMilliseconds(30));
        MappingAssert(button.IsEnabled && vm.BluetoothConnectionActionText == IPhoneMirror.App.Localization.LocalizationService.Get("StopBluetoothControl"),
            "Starting Bluetooth disabled the toolbar button or left a start/pause tooltip.");
        button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while ((vm.IsBluetoothControlEnabled || vm.BluetoothControlTargetUdid is not null ||
            (bool)KeyboardField(vm, "_bluetoothControlStopping")) && DateTime.UtcNow < deadline)
            AdvanceDispatcher(TimeSpan.FromMilliseconds(10));
        MappingAssert(!vm.IsBluetoothControlEnabled && vm.BluetoothControlTargetUdid is null &&
            vm.BluetoothConnectionActionText == IPhoneMirror.App.Localization.LocalizationService.Get("StartBluetoothControl"),
            "The toolbar click paused or retained Bluetooth instead of closing the connection.");
        Console.WriteLine("PASS Bluetooth toolbar: enabled after startup; click stops the connection and restores start tooltip.");
    }

    private static void TestAbsoluteWindowGeometry(MainWindow window, DeviceViewModel device)
    {
        void Pointer(PreviewPointerKind kind, int width, int height, uint sourceWidth, uint sourceHeight, int rotation)
        {
            var rect = PreviewCoordinateMapper.ContentRect(width, height, sourceWidth, sourceHeight);
            KeyboardCall(window, "OnIndependentPointerInput", device.Udid,
                new PreviewPointerEventArgs(kind, (int)(rect.Left + rect.Width * .2), (int)(rect.Top + rect.Height * .3),
                    kind is PreviewPointerKind.ButtonDown or PreviewPointerKind.ButtonUp ? (byte)1 : (byte)0,
                    0, width, height, sourceWidth, sourceHeight, rotation, 0, 0) { WindowsButtons = 1 });
        }
        foreach (var change in new[] { "resize", "source", "rotation1", "rotation2", "rotation3", "fullscreen" })
        {
            Pointer(PreviewPointerKind.Reset, 400, 800, 400, 800, 0);
            Pointer(PreviewPointerKind.ButtonDown, 400, 800, 400, 800, 0);
            MappingAssert((byte)KeyboardField(window, "_controlButtons") == 1, "Geometry fixture did not begin a drag.");
            var generation = (long)KeyboardField(window, "_windowBluetoothPointerGeneration");
            var rotation = change.StartsWith("rotation") ? change[^1] - '0' : 0;
            var width = change == "resize" ? 600 : change == "fullscreen" ? 1920 : 400;
            var height = change == "fullscreen" ? 1080 : 800;
            var sourceWidth = change == "source" ? 800u : 400u;
            Pointer(PreviewPointerKind.Move, width, height, sourceWidth, 800, rotation);
            MappingAssert((byte)KeyboardField(window, "_controlButtons") == 0 &&
                (long)KeyboardField(window, "_windowBluetoothPointerGeneration") > generation,
                $"Changing {change} while held continued a drag with incompatible coordinates.");
            var position = ((double X, double Y))KeyboardField(window, "_absoluteWindowMousePosition");
            // Preview rotation is inverted when mapping the displayed point
            // back to device coordinates, matching the current mouse mapper.
            var expected = rotation switch { 1 => (.3, .8), 2 => (.8, .7), 3 => (.7, .2), _ => (.2, .3) };
            MappingAssert(Math.Abs(position.X - expected.Item1) < .01 && Math.Abs(position.Y - expected.Item2) < .01,
                "Absolute input used the old geometry or incorrect preview rotation.");
            Pointer(PreviewPointerKind.ButtonUp, width, height, sourceWidth, 800, rotation);
            MappingAssert((byte)KeyboardField(window, "_controlButtons") == 0,
                "The old Windows button-up restarted a gesture after geometry changed.");
        }
        Pointer(PreviewPointerKind.Reset, 400, 800, 400, 800, 0);
        Console.WriteLine("PASS absolute window geometry: resize, source changes, all preview rotations and full screen release an old drag.");
    }

    private static async Task TestAbsoluteMouseBacklogAsync()
    {
        foreach (var absolute in new[] { false, true })
        {
            var reports = new List<byte[]>();
            await using var service = new BluetoothHidMouseService((id, payload, guard) =>
            {
                if (id == 2 && guard?.Invoke() != false) reports.Add(payload.ToArray());
                return Task.FromResult(true);
            });
            SetKeyboardField(service, "_useAbsoluteMouse", absolute);
            SetKeyboardField(service, "_targetDeviceUdid", "backlog");
            Task Point(double x, byte buttons) => absolute
                ? service.SendAbsoluteMouseAsync(x, .5, buttons, 0, "backlog", () => true)
                : service.SendMouseAsync((int)(x * 100), 0, buttons, 0, "backlog", () => true, true);
            Task Pump() => (Task)KeyboardCall(service, "PumpReportsAsync", KeyboardField(service, "_mousePumpGeneration"))!;
            SetKeyboardField(service, "_mousePumpRunning", true);
            await Point(.2, 1);
            await Pump();
            var initial = reports.Single();
            reports.Clear();
            SetKeyboardField(service, "_mousePumpRunning", true);
            await Point(.2, 0);
            for (var i = 0; i < 32; i++)
            {
                await Point(.8, 1);
                await Point(.8, 0);
            }
            await Point(.9, 1);
            await Point(.9, 0);
            await Pump();
            MappingAssert(reports.Count > 0 && reports[0][0] == 0 && reports[0][5] == 0 &&
                (absolute ? reports[0].AsSpan(1, 4).SequenceEqual(initial.AsSpan(1, 4)) : reports[0].All(b => b == 0)),
                $"Queue overflow ({absolute}) lost the release of an already held button.");
            MappingAssert(reports.Last()[0] == 0 && (!absolute || reports.Where(p => p[0] != 0)
                .All(p => (p[1] | p[2] << 8) == Math.Round(.9 * 32767))),
                "Queue overflow turned a later independent click into drag movement or left a button held.");
        }
        Console.WriteLine("PASS mouse queue overflow: release precedes new gestures in relative and absolute mode.");
    }

    private static void TestAbsoluteMouseReportMap()
    {
        MappingAssert(BluetoothHidMouseService.SupportsAbsoluteMouseProtocol(0x01) &&
            !BluetoothHidMouseService.SupportsAbsoluteMouseProtocol(0x00),
            "Absolute mouse must wait for HID Report Protocol before accepting input.");
        var relative = BluetoothHidMouseService.CreateReportMap(absolute: false);
        var absolute = BluetoothHidMouseService.CreateReportMap(absolute: true);
        ReadOnlySpan<byte> relativeAxes =
            [0x09, 0x30, 0x09, 0x31, 0x16, 0x01, 0x80, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x06];
        ReadOnlySpan<byte> absoluteAxes =
            [0x09, 0x30, 0x09, 0x31, 0x16, 0x00, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02];
        AssertMouseCollection(relative, 2, relativeAxes);
        AssertMouseCollection(absolute, 7, absoluteAxes);
        MappingAssert(BluetoothHidMouseService.PrimaryMouseReportId(absolute: false) == 2 &&
            BluetoothHidMouseService.PrimaryMouseReportId(absolute: true) == 7 &&
            absolute.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x85, 0x02]) < 0 &&
            absolute.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x85, 0x06]) < 0 &&
            relative.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x85, 0x07]) < 0,
            "Absolute mode exposed a relative pointer report or reused its report ID.");
        Console.WriteLine("PASS Bluetooth report maps: distinct mouse report IDs and a single absolute X/Y collection in absolute mode.");

        static void AssertMouseCollection(byte[] map, byte id, ReadOnlySpan<byte> axes)
        {
            ReadOnlySpan<byte> header = [0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, id];
            var offset = map.AsSpan().IndexOf(header);
            var collection = offset < 0 ? ReadOnlySpan<byte>.Empty : map.AsSpan(offset + header.Length);
            var end = collection.IndexOf((byte)0xC0);
            MappingAssert(end >= 0 && collection[..end].IndexOf(axes) >= 0,
                $"Mouse report {id} does not describe the expected 16-bit X/Y axes.");
        }
    }

    private static async Task TestAbsoluteMouseRecoveryOrderingAsync()
    {
        foreach (var failures in new[] { 0, 1, 2 })
        {
            const string target = "absolute-recovery-order";
            var failRelease = failures != 0;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reports = new List<(int X, byte Buttons)>();
            await using var service = new BluetoothHidMouseService((id, payload, guard) =>
            {
                if (id != 2 || guard?.Invoke() == false) return Task.FromResult(true);
                var x = payload[1] | payload[2] << 8;
                reports.Add((x, payload[0]));
                if (reports.Count == (failRelease ? 2 : 1))
                {
                    entered.TrySetResult();
                    return failed.Task;
                }
                if (failures == 2 && reports.Count == 3) return Task.FromResult(false);
                if (x == (int)Math.Round(.8 * 32767)) delivered.TrySetResult();
                return Task.FromResult(true);
            });
            SetKeyboardField(service, "_useAbsoluteMouse", true);
            SetKeyboardField(service, "_targetDeviceUdid", target);
            service.StatusChanged += (_, _) =>
            {
                if (service.HasTransportFailure) delivered.TrySetResult();
            };
            Task Point(double x, byte buttons = 0) => service.SendAbsoluteMouseAsync(x, .4, buttons, 0, target, () => true);
            if (failRelease) await Point(.2, 1);
            await Point(.3);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Point(.8, failRelease ? (byte)1 : (byte)0);
            failed.TrySetResult(false);
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            byte[] expectedButtons = failures switch { 0 => [0, 0], 1 => [1, 0, 0, 1], _ => [1, 0, 0] };
            MappingAssert(reports.Select(report => report.Buttons).SequenceEqual(expectedButtons) &&
                (!failRelease || reports[1] == reports[2]) && service.HasTransportFailure == (failures == 2),
                "Absolute recovery discarded the newest hover point or delivered a press before retrying the previous release.");
        }
        Console.WriteLine("PASS absolute recovery: newest hover survives, release is retried before the next press, and repeated release failure closes the route.");
    }

    private static void TestAbsoluteMouseSettings(App app, MainViewModel vm)
    {
        var root = Path.Combine(Path.GetTempPath(), "iphoneMirror-absolute-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = KeyboardField(app, "_settingsStore");
        var snapshot = app.UpdateSettings.Clone();
        var preview = app.IsUiPreviewMode;
        try
        {
            var path = Path.Combine(root, "settings.json");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(path));
            app.IsUiPreviewMode = false;
            SetKeyboardField(vm, "_bluetoothControlEnabled", false);
            SetKeyboardField(vm, "_bluetoothControlStarting", false);
            app.UpdateSettings.BluetoothWindowMouseEnabled = false;
            vm.PointerMode = BluetoothPointerMode.Visual;
            MappingAssert(vm.VisualPointer && !vm.BluetoothWindowMouseEnabled && vm.ShowDesktopPointer &&
                new UpdateSettingsStore(path).Load().PointerMode == BluetoothPointerMode.Visual,
                "Visual positioning must survive a restart without enabling absolute HID.");
            SetKeyboardField(vm, "_bluetoothControlEnabled", true);
            vm.PointerMode = BluetoothPointerMode.Absolute;
            MappingAssert(vm.VisualPointer, "Cannot switch to absolute HID during a relative connection.");
            vm.PointerMode = BluetoothPointerMode.Hidden;
            MappingAssert(!vm.VisualPointer && !vm.ShowDesktopPointer,
                "Switching to the hidden cursor should preserve the relative connection.");
            SetKeyboardField(vm, "_bluetoothControlEnabled", false);
            vm.PointerMode = BluetoothPointerMode.Absolute;
            MappingAssert(new UpdateSettingsStore(path).Load().BluetoothWindowMouseEnabled,
                "Absolute positioning opt-in did not survive a disk save and reload.");
            foreach (var state in new[] { "_bluetoothControlEnabled", "_bluetoothControlStarting" })
            {
                SetKeyboardField(vm, state, true);
                vm.PointerMode = BluetoothPointerMode.Hidden;
                MappingAssert(!vm.CanConfigureBluetoothWindowMouse && vm.BluetoothWindowMouseEnabled,
                    "An active or starting connection admitted an incompatible report-map change.");
                SetKeyboardField(vm, state, false);
            }
            var blocker = Path.Combine(root, "file-as-directory");
            File.WriteAllText(blocker, "blocked");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blocker, "settings.json")));
            vm.PointerMode = BluetoothPointerMode.Hidden;
            MappingAssert(vm.BluetoothWindowMouseEnabled, "A failed save did not roll back the experimental opt-in.");
            SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(path));
            vm.PointerMode = BluetoothPointerMode.Hidden;
            MappingAssert(!new UpdateSettingsStore(path).Load().BluetoothWindowMouseEnabled,
                "Disabling absolute positioning did not survive restart.");
            File.WriteAllText(path, "{}");
            MappingAssert(!new UpdateSettingsStore(path).Load().BluetoothWindowMouseEnabled,
                "Existing settings without the experimental field enabled it during migration.");

            const int oldAbsoluteReportMapVersion = 6;
            app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion = oldAbsoluteReportMapVersion;
            vm.ControlStatus.Begin(ControlStatusMode.Bluetooth, "report-map regression");
            Task<bool> Confirm(int version) => (Task<bool>)KeyboardCall(vm, "ConfirmBluetoothHidReportMapChangeAsync",
                version, CancellationToken.None)!;
            var confirmation = Confirm(BluetoothHidProtocol.AbsoluteMouseReportMapVersion);
            MappingAssert(!confirmation.IsCompleted && vm.ControlStatus.Current?.Prompt is not null,
                "Upgrading the absolute report map skipped the cached-pairing repair prompt.");
            vm.ControlStatus.ResolvePrompt(new(ControlPromptAction.Cancel));
            AwaitMapping(confirmation);
            MappingAssert(!confirmation.Result && app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion == oldAbsoluteReportMapVersion,
                "Cancelling the descriptor-change prompt accepted an incompatible cached pairing.");
            var service = (BluetoothHidMouseService)KeyboardField(vm, "_bluetoothControl");
            var previous = oldAbsoluteReportMapVersion;
            foreach (var absolute in new[] { true, false })
            {
                var version = absolute ? BluetoothHidProtocol.AbsoluteMouseReportMapVersion : BluetoothHidProtocol.ReportMapVersion;
                confirmation = Confirm(version);
                MappingAssert(!confirmation.IsCompleted, "A descriptor change reused the previous mode's acknowledgment.");
                vm.ControlStatus.ResolvePrompt(new(ControlPromptAction.Primary));
                AwaitMapping(confirmation);
                MappingAssert(confirmation.Result && app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion == previous &&
                    new UpdateSettingsStore(path).Load().BluetoothHidReportMapAcknowledgedVersion != version,
                    "Continuing before HID connects incorrectly saved the new descriptor version.");
                SetKeyboardField(service, "_useAbsoluteMouse", absolute);
                SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(Path.Combine(blocker, "settings.json")));
                KeyboardCall(vm, "RememberBluetoothHidReportMap");
                MappingAssert(app.UpdateSettings.BluetoothHidReportMapAcknowledgedVersion == previous,
                    "A failed descriptor version save hid the next repair prompt.");
                SetKeyboardField(app, "_settingsStore", new UpdateSettingsStore(path));
                KeyboardCall(vm, "RememberBluetoothHidReportMap");
                MappingAssert(new UpdateSettingsStore(path).Load().BluetoothHidReportMapAcknowledgedVersion == version,
                    "A verified descriptor version did not survive a restart.");
                confirmation = Confirm(version);
                MappingAssert(confirmation.IsCompletedSuccessfully && confirmation.Result,
                    "An unchanged acknowledged descriptor prompted again.");
                previous = version;
            }
        }
        finally
        {
            app.IsUiPreviewMode = preview;
            app.RestoreUpdateSettings(snapshot);
            SetKeyboardField(app, "_settingsStore", store);
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS experimental setting: disk roundtrip, migration default, active/start guards, failed-save rollback and both report-map prompts.");
    }

    private static async Task TestAbsoluteMouseTimeoutAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = 0;
        Func<bool>? savedGuard = null;
        byte reportId = 0;
        await using var service = new BluetoothHidMouseService(async (id, payload, guard) =>
        {
            if (id != 2 || payload[0] != 0) return true;
            reportId = id;
            savedGuard = guard;
            entered.TrySetResult();
            await complete.Task;
            if (guard?.Invoke() != false) Interlocked.Increment(ref admitted);
            return true;
        });
        SetKeyboardField(service, "_useAbsoluteMouse", true);
        SetKeyboardField(service, "_targetDeviceUdid", "absolute-timeout");
        SetKeyboardField(service, "_mousePumpRunning", true);
        await service.SendAbsoluteMouseAsync(.8, .7, 1, 0, "absolute-timeout", () => true);
        await (Task)KeyboardCall(service, "PumpReportsAsync", KeyboardField(service, "_mousePumpGeneration"))!;
        var pause = service.PauseInputAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        MappingAssert(!await pause.WaitAsync(TimeSpan.FromSeconds(3)) && reportId == 2 && savedGuard?.Invoke() == false,
            "An absolute-mode release timeout succeeded or left late delivery authorized.");
        complete.SetResult();
        await Task.Delay(30);
        MappingAssert(admitted == 0, "A timed-out absolute release reached the device after its deadline.");
        Console.WriteLine("PASS absolute release timeout: the mouse release is required and late delivery stays revoked.");
    }
}
