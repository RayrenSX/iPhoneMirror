using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using Mode = IPhoneMirror.App.Services.ReverseControlMode;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static void TestControlContinuity(MainViewModel vm, App app, DeviceViewModel phone,
        DeviceCaptureState state, DeviceSessionManager sessions, Dictionary<string, DeviceControlSession> controls,
        DeviceBindingManager bindings, Guid profile, Action closeStatus)
    {
        var air = DeviceViewModel.FromNative(new NativeDeviceInfo
            { Udid = "airplay://priority", Name = "Priority", State = ConnectionState.Ready });
        bindings.Bind(profile, DeviceIdentityType.AirPlay, air.Udid, air.Name, null, true);
        vm.Devices.Add(air);
        using var other = new NativeSessionHandle(909, ownsHandle: false);
        var alias = new DeviceCaptureState { Udid = air.Udid, Handle = other, HasMirroringVideo = true };
        sessions.Set(alias);
        var resolver = new DeviceIdentityResolver(bindings);
        var attempts = new List<Mode>();
        var frame = new NativeCaptureStatus { State = CaptureState.Streaming, Width = 720, Height = 1280 };
        void Bluetooth(string? id, bool ready = true)
        {
            SetKeyboardField(vm, "_bluetoothControlDeviceUdid", id);
            SetKeyboardField(vm, "_bluetoothControlEnabled", id != null);
            SetKeyboardField(vm, "_bluetoothControlConnected", id != null && ready);
            SetKeyboardField(vm, "_bluetoothControlCalibrated", id != null && ready);
        }
        Task Connect(string id, Mode mode)
        {
            attempts.Add(mode);
            if (mode == Mode.Bluetooth) Bluetooth(id);
            else
            {
                var control = controls[id];
                control.AppleUdid = phone.Udid;
                control.Binding = resolver.ResolveControlBinding(id == phone.Udid ? phone : air, mode);
                if (mode == Mode.Usb)
                {
                    control.WiredTarget = id;
                    control.WiredConnected = control.WiredEnabled = true;
                    control.ControlStatus.Ready(ControlStatusMode.Usb, phone.Name);
                }
                else
                {
                    control.WirelessTarget = id;
                    control.WirelessConnected = control.WirelessEnabled = true;
                    control.ControlStatus.Ready(ControlStatusMode.Wireless, phone.Name);
                }
            }
            return Task.CompletedTask;
        }
        void Reset(Mode first = Mode.Usb, bool fallback = true)
        {
            closeStatus();
            attempts.Clear();
            controls.Clear();
            Bluetooth(null);
            state.ResetRuntimeObservations();
            alias.ResetRuntimeObservations();
            app.UpdateSettings.PreferredControl = app.UpdateSettings.MirroringAutoControlMode = first;
            app.UpdateSettings.ControlFallback = fallback;
            app.UpdateSettings.ReverseBackupOrder = false;
            vm.ControlConnector = Connect;
        }
        void Poll(DeviceCaptureState? mirror = null, NativeCaptureStatus? sample = null)
        {
            KeyboardCall(vm, "ObserveMirroringVideo", mirror ?? state, sample ?? frame);
            KeyboardCall(vm, "TryStartMirroringControl", mirror ?? state, sample ?? frame);
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
        }
        void Verify(params Mode[] expected) => InteractionAssert(attempts.SequenceEqual(expected),
            $"Expected [{string.Join(",", expected)}], got [{string.Join(",", attempts)}].");
        void ExhaustUsb()
        {
            var control = controls[phone.Udid];
            InteractionAssert(control.WiredRecovery.TryTakeFinalRetry(), "Missing final retry budget.");
            WaitReviewTask(control.WiredOperation.RunAsync(token =>
                (Task)KeyboardCall(vm, "RetryUsbControlAsManualAsync", control, phone, token)!));
            AdvanceDispatcher(TimeSpan.FromMilliseconds(50));
        }
        bool LoseWireless()
        {
            var control = controls[phone.Udid];
            control.WirelessConnected = control.WirelessEnabled = false;
            control.WirelessTarget = null;
            return (bool)KeyboardCall(vm, "TryContinueControl", phone.Udid, Mode.Wireless)!;
        }

        try
        {
            Reset(Mode.Wireless);
            Poll(alias, new NativeCaptureStatus { State = CaptureState.Streaming, AudioChannels = 2, AudioSampleRate = 48000 });
            alias.UpdateProtectionState(true, true, 48000, 2);
            Poll(alias);
            InteractionAssert(!alias.AutoControlAttempted, "Audio or protected content consumed startup.");
            alias.UpdateProtectionState(false, false, 0, 0);
            Poll(alias);
            Poll(alias);
            Verify(Mode.Wireless);
            Console.WriteLine("PASS audio-only and protected AirPlay wait for usable video on the same session.");

            Reset();
            Bluetooth(air.Udid);
            Poll();
            InteractionAssert(!state.AutoControlAttempted && !vm.CanToggleControlFor(phone.Udid),
                "A second source was allowed to take the same phone.");
            Verify();
            InteractionAssert(vm.ControlButtonStatus == Localization.LocalizationService.Get("MultiDeviceControlAlreadyActive"),
                "The second mirror did not explain why control was unavailable.");
            Bluetooth(null);
            Poll();
            Verify(Mode.Usb);
            WaitReviewTask(vm.ToggleControlAsync(phone.Udid));
            vm.DefaultControlMethod = vm.ControlMethods.Single(x => x.Mode == Mode.Wireless);
            Poll();
            Poll(alias);
            Verify(Mode.Usb);
            InteractionAssert(state.ControlStoppedByUser && alias.ControlStoppedByUser, "Manual stop did not apply to both mirrors.");
            Console.WriteLine("PASS Bluetooth ownership and explicit stop survive alias polling and preference changes.");

            Reset(Mode.Bluetooth, false);
            Bluetooth("different-device");
            Poll();
            InteractionAssert(!state.AutoControlAttempted, "Busy Bluetooth consumed startup.");
            Bluetooth(null);
            Poll();
            Verify(Mode.Bluetooth);
            vm.AutoControlEnabled = false;
            InteractionAssert(vm.IsBluetoothControlTarget(phone.Udid), "Turning off auto-start disconnected a ready phone.");
            Reset(Mode.Bluetooth, false);
            vm.ControlConnector = (id, mode) => { Bluetooth(id, ready: false); return Task.CompletedTask; };
            Poll();
            InteractionAssert(vm.IsBluetoothControlTarget(phone.Udid), "Missing Bluetooth waiting state.");
            vm.AutoControlEnabled = false;
            AdvanceDispatcher(TimeSpan.FromMilliseconds(80));
            InteractionAssert(!vm.IsBluetoothControlEnabled, "Auto-off left Bluetooth waiting for a phone.");
            Reset(Mode.Bluetooth);
            SetKeyboardField(vm, "_isBusy", true);
            Poll();
            Verify();
            SetKeyboardField(vm, "_isBusy", false);
            Poll();
            Verify(Mode.Bluetooth);
            Reset();
            SetKeyboardField(vm, "_nativeKeyboardChanging", true);
            Poll();
            Verify();
            SetKeyboardField(vm, "_nativeKeyboardChanging", false);
            Poll();
            Verify(Mode.Usb);
            Console.WriteLine("PASS temporary Bluetooth, application and keyboard activity defer automatic startup.");

            foreach (var mode in new[] { Mode.Usb, Mode.Wireless })
            {
                Reset(mode);
                vm.ControlConnector = null;
                var gate = (SemaphoreSlim)KeyboardField(vm, "_lockdownHandshakeGate");
                InteractionAssert(gate.Wait(0), "Handshake gate unavailable.");
                try
                {
                    Poll();
                    var c = controls[phone.Udid];
                    var operation = mode == Mode.Usb ? c.WiredOperation : c.WirelessOperation;
                    InteractionAssert(c.Starting && !operation.PendingTask.IsCompleted, "Startup did not reach handshake.");
                    vm.AutoControlEnabled = false;
                    WaitReviewTask(operation.PendingTask);
                    WaitReviewTask(c.StopOperation.PendingTask);
                    Poll();
                    InteractionAssert(!c.Starting && !c.Enabled && !c.Stopping &&
                        c.WiredBridge == null && c.WirelessBridge == null && !vm.IsBluetoothControlEnabled &&
                        c.ControlStatus.Current?.Stage == ControlStage.Cancelled,
                        "Auto-off left a pending transport or started a backup.");
                }
                finally { gate.Release(); }
            }
            Console.WriteLine("PASS auto-off cancels in-flight USB and wireless handshakes before any device I/O.");

            Reset();
            state.HasMirroringVideo = true;
            var manual = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.ControlConnector = async (id, mode) =>
            {
                await manual.Task;
                await Connect(id, mode);
            };
            var start = vm.ToggleControlAsync(phone.Udid);
            vm.AutoControlEnabled = false;
            manual.SetResult();
            WaitReviewTask(start);
            Verify(Mode.Usb);
            InteractionAssert(controls[phone.Udid].WiredEnabled && state.ControlRecovery != null,
                "Auto-off cancelled a manual request or removed its backups.");
            WaitReviewTask(vm.ToggleControlAsync(phone.Udid));

            Reset();
            Poll();
            var handle = state.Handle;
            ExhaustUsb();
            Verify(Mode.Usb, Mode.Wireless);
            // Exercise the real retry loop. Reject admission before any bridge
            // can be started, including on machines with attached phones.
            var originalGate = (SemaphoreSlim)KeyboardField(vm, "_lockdownHandshakeGate");
            var unavailable = new SemaphoreSlim(1, 1);
            unavailable.Dispose();
            SetKeyboardField(vm, "_lockdownHandshakeGate", unavailable);
            try
            {
                WaitReviewTask((Task)KeyboardCall(vm, "RecoverWirelessControlAsync", controls[phone.Udid], null)!,
                    TimeSpan.FromSeconds(15));
            }
            finally { SetKeyboardField(vm, "_lockdownHandshakeGate", originalGate); }
            Poll();
            Verify(Mode.Usb, Mode.Wireless, Mode.Bluetooth);
            InteractionAssert(state.Handle == handle && state.ControlRecovery == null && vm.IsBluetoothControlTarget(phone.Udid),
                "A handover changed the mirror or reset its retry order.");
            Reset(Mode.Wireless);
            Poll();
            vm.ControlFallback = false;
            InteractionAssert(!LoseWireless(), "Disabling fallback was ignored.");
            Poll();
            Verify(Mode.Wireless);
            Reset(Mode.Wireless);
            Poll();
            KeyboardCall(vm, "CheckControlFailure", phone.Udid, new InvalidOperationException(), "apple_device_locked");
            InteractionAssert(!LoseWireless(), "A locked phone silently switched transport.");
            Reset(Mode.Wireless);
            Poll();
            state.UpdateProtectionState(true, true, 48000, 2);
            InteractionAssert(!LoseWireless(), "A protected preview admitted a new route.");
            Reset(Mode.Bluetooth);
            Poll();
            WaitReviewTask((Task)KeyboardCall(vm, "HandleBluetoothFailureAsync", "fixture")!);
            Verify(Mode.Bluetooth, Mode.Usb);
            Console.WriteLine("PASS bounded USB → Wi-Fi → Bluetooth handover, Bluetooth failure and recovery guards.");
        }
        finally
        {
            SetKeyboardField(vm, "_isBusy", false);
            SetKeyboardField(vm, "_nativeKeyboardChanging", false);
            Reset();
            sessions.Remove(air.Udid);
            vm.Devices.Remove(air);
            vm.ControlConnector = null;
        }
    }
}
