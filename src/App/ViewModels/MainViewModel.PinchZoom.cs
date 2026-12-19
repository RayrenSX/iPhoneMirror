using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal PinchZoomRoute? CapturePinchZoomRoute(string target, Func<bool> allowed, Func<double, double, (double X, double Y)> transform)
        => CaptureMultiFingerRoute(target, allowed, transform, 2);

    internal PinchZoomRoute? CaptureMultiFingerRoute(string target, Func<bool> allowed,
        Func<double, double, (double X, double Y)> transform, int fingers)
    {
        if (fingers is not (2 or 3)) throw new ArgumentOutOfRangeException(nameof(fingers));
        var humanGuard = AutomationHumanGuard(target);
        var control = FindControl(target);
        var bridge = GetReadyUsbControlBridge(target);
        if (!humanGuard() || control is null || control.Starting || control.Stopping ||
            bridge is null || bridge.AuthMode == "indigo" || control.Router.AppleUdid is null || IsBluetoothControlTarget(target)) return null;
        var apple = control.Router.AppleUdid;
        var mode = control.WiredEnabled && ReferenceEquals(control.WiredBridge, bridge)
            ? ReverseControlMode.Usb : ReverseControlMode.Wireless;
        var routerGeneration = control.Router.Generation;
        var bridgeGeneration = bridge.InputGeneration;
        bool SameSession() => bridge.IsReady && bridge.InputGeneration == bridgeGeneration &&
            control.Router.Owns(apple, mode, routerGeneration);
        bool Current() => humanGuard() && !_disposed && SameSession() &&
            (ReferenceEquals(control.WiredBridge, bridge) || ReferenceEquals(control.WirelessBridge, bridge)) && allowed();
        if (!Current()) return null;
        var first = Interlocked.Add(ref _nextTouchPointerId, fingers) - fingers + 1;
        return new(target, Current, async (action, x, y, radius, token) =>
        {
            if (!SameSession() || (action != "up" && !Current())) throw new OperationCanceledException();
            var points = new TouchPoint[fingers];
            for (var i = 0; i < fingers; ++i)
            {
                var point = transform(x + radius * (2.0 * i / (fingers - 1) - 1), y);
                points[i] = new TouchPoint(first + i, action, point.X, point.Y);
            }
            await bridge.SendTouchBatchAsync(points,
                DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(), Interlocked.Increment(ref _usbTouchSequence),
                token, () => Current() && !token.IsCancellationRequested, bridgeGeneration,
                requireAllContacts: action == "down");
        });
    }
}
