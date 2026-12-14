using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.ViewModels;

internal sealed partial class MainViewModel
{
    internal PinchZoomRoute? CapturePinchZoomRoute(string target, Func<bool> allowed, Func<double, double, (double X, double Y)> transform)
    {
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
        var second = Interlocked.Add(ref _nextTouchPointerId, 2);
        var first = second - 1;
        return new(target, Current, async (action, x, y, radius, token) =>
        {
            if (!SameSession() || (action != "up" && !Current())) throw new OperationCanceledException();
            var a = transform(x - radius, y);
            var b = transform(x + radius, y);
            await bridge.SendTouchBatchAsync([
                new TouchPoint(first, action, a.X, a.Y),
                new TouchPoint(second, action, b.X, b.Y)],
                DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(), Interlocked.Increment(ref _usbTouchSequence),
                token, () => Current() && !token.IsCancellationRequested, bridgeGeneration,
                requireAllContacts: action == "down");
        });
    }
}
