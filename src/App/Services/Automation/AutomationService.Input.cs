using System.Diagnostics;
using Lease = IPhoneMirror.App.Services.Automation.AutomationOwnership.Lease;
using KeyState = (byte Modifier, byte Usage);

namespace IPhoneMirror.App.Services.Automation;

internal sealed partial class AutomationService
{
    internal Func<BluetoothShortcutAction, DirectKeyboardRoute, Func<bool>, Task<bool>>? Shortcut { get; init; }
    internal static readonly Dictionary<string, BluetoothShortcutAction> SystemActions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["home"] = BluetoothShortcutAction.Home, ["app_switcher"] = BluetoothShortcutAction.AppSwitcher,
        ["control_center"] = BluetoothShortcutAction.ControlCenter, ["notification_center"] = BluetoothShortcutAction.NotificationCenter,
        ["volume_up"] = BluetoothShortcutAction.VolumeUp, ["volume_down"] = BluetoothShortcutAction.VolumeDown,
        ["lock"] = BluetoothShortcutAction.LockScreen, ["siri"] = BluetoothShortcutAction.Siri, ["dock"] = BluetoothShortcutAction.Dock
    };

    private static void RequireNoHeldKeys(Lease lease)
    {
        if (lease.HeldKeys.Count > 0)
            throw new AutomationException("CONTROL_LOCKED", "Release held keys first.");
    }

    private static Task WriteKeysAsync(DirectKeyboardRoute route, IEnumerable<KeyState> keys, Func<bool>? current)
    {
        byte modifiers = 0;
        var usages = new List<byte>();
        foreach (var key in keys)
        {
            modifiers |= key.Modifier;
            if (key.Usage != 0) usages.Add(key.Usage);
        }
        if (route.Transport != "BluetoothDirect")
            for (var i = 0; i < 8; ++i)
                if ((modifiers & (1 << i)) != 0) usages.Add((byte)(0xe0 + i));
        return route.SendAsync(modifiers, usages, current);
    }

    private static async Task ClearHeldKeysAsync(Lease lease)
    {
        if (lease.HeldKeys.Count == 0 || lease.Target.KeyboardRoute is not { } route) return;
        await route.SendAsync(0, [], null);
        lease.HeldKeys.Clear();
    }

    private async Task KeyboardAsync(Lease lease, AutomationTarget target, string action,
        AutomationInput request, Func<bool> current, CancellationToken ct)
    {
        var route = lease.Target.KeyboardRoute;
        Supported(route is not null && (action == "shortcut" ? target.Device.Capabilities.Shortcuts : target.Device.Capabilities.Keyboard));
        bool Allowed() => !ct.IsCancellationRequested && current() && route!.IsCurrent();
        if (action == "key" && lease.HeldKeys.Count == 0)
        {
            var (modifier, usage) = ParseKey(request.Key);
            await input.KeyAsync(route!, modifier, usage, Allowed, ct);
            return;
        }
        var gate = input.KeyboardGate(route!);
        await gate.WaitAsync(ct);
        try
        {
            if (!Allowed()) throw new OperationCanceledException();
            if (action == "shortcut")
            {
                RequireNoHeldKeys(lease);
                if (!SystemActions.TryGetValue(request.Shortcut ?? "", out var shortcut))
                    throw new AutomationException("INVALID_REQUEST", "Unknown system shortcut.", 400);
                Supported(Shortcut is not null && await Shortcut(shortcut, route!, Allowed));
                return;
            }
            var keys = action == "hotkey"
                ? request.Keys is { Length: >= 2 and <= 10 } names ? names.Select(ParseKey).ToArray()
                    : throw new AutomationException("INVALID_REQUEST", "Provide 2..10 keys.", 400)
                : new[] { ParseKey(request.Key) };
            var next = new HashSet<KeyState>(lease.HeldKeys);
            foreach (var key in keys)
                if (!(action == "key-up" ? next.Remove(key) : next.Add(key)))
                    throw new AutomationException("INVALID_REQUEST", "Key is already pressed or was not held.", 400);
            if (next.Count(k => k.Usage != 0) > 6)
                throw new AutomationException("INVALID_REQUEST", "At most six non-modifier keys.", 400);
            try
            {
                await WriteKeysAsync(route!, next, Allowed);
                if (!Allowed()) throw new OperationCanceledException();
                if (action is "key-down" or "key-up")
                {
                    lease.HeldKeys.Clear();
                    lease.HeldKeys.UnionWith(next);
                }
                else
                {
                    await Task.Delay(40, ct);
                    await WriteKeysAsync(route!, lease.HeldKeys, lease.HeldKeys.Count == 0 ? null : Allowed);
                    if (!Allowed()) throw new OperationCanceledException();
                }
            }
            catch
            {
                lease.HeldKeys.UnionWith(next);
                await ClearHeldKeysAsync(lease);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private static async Task TwoFingerAsync(Lease lease, AutomationTarget target, string action,
        AutomationInput request, Func<bool> current, CancellationToken ct)
    {
        Supported(target.Device.Capabilities.TouchBatch);
        var geometry = target.Device.Geometry;
        CapturePoint(geometry, request.X, request.Y);
        double cx = request.X!.Value, cy = request.Y!.Value;
        var seconds = request.Duration ?? .35;
        if (!double.IsFinite(seconds) || seconds is < .05 or > 10)
            throw new AutomationException("INVALID_DURATION", "Duration must be 0.05..10 seconds.", 422);
        var radius = request.Radius ?? 0;
        var scale = action == "pinch" ? request.Scale ?? 0 : 1;
        var degrees = action == "rotate" ? request.Degrees ?? 0 : 0;
        if (!double.IsFinite(radius) || !double.IsFinite(scale) || !double.IsFinite(degrees) ||
            radius <= 0 || scale <= 0 || Math.Abs(degrees) > 360 || (degrees == 0 && scale == 1))
            throw new AutomationException("INVALID_REQUEST", "Provide a positive radius and a nontrivial scale or rotation up to 360 degrees.", 400);
        var route = RequireTouchRoute(target, current);
        var contacts = new[] { new AutomationOwnership.Contact(route.NextPointerId()), new AutomationOwnership.Contact(route.NextPointerId()) };
        // Preflight every sample, including intermediate arcs, before pressing either finger.
        var steps = (int)Math.Ceiling(seconds * 60);
        var frames = new TouchPoint[steps + 1][];
        for (int i = 0; i <= steps; ++i)
        {
            double t = (double)i / steps, angle = degrees * Math.PI / 180 * t;
            var r = radius * (1 + (scale - 1) * t);
            frames[i] = contacts.Select((c, index) =>
            {
                var offset = index == 0 ? -r : r;
                var p = CapturePoint(geometry, cx + offset * Math.Cos(angle), cy + offset * Math.Sin(angle));
                var mapped = route.Transform(p.X, p.Y);
                return new TouchPoint(c.PointerId, i == 0 ? "down" : "move", mapped.X, mapped.Y);
            }).ToArray();
        }
        lease.Touch = route;
        foreach (var contact in contacts) lease.Contacts.Add(contact.Id, contact);
        try
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i <= steps; ++i)
            {
                var delay = TimeSpan.FromSeconds(seconds * i / steps) - timer.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                ct.ThrowIfCancellationRequested();
                if (!current()) throw new OperationCanceledException();
                for (int j = 0; j < contacts.Length; ++j)
                    contacts[j].Position = (frames[i][j].NormalizedX, frames[i][j].NormalizedY);
                await route.SendAsync(frames[i], ct);
            }
        }
        finally { await ReleaseContactsAsync(lease); }
    }
}
