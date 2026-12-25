using System.Diagnostics;
using System.Text;

namespace IPhoneMirror.App.Services.Automation;

internal sealed partial class AutomationService(IAutomationBackend backend, AutomationOwnership ownership,
    DeviceInputService input) : IAsyncDisposable
{
    private readonly KeyboardMappingExecutor _gestures = new();
    private readonly CancellationTokenSource _stop = new();
    private AutomationScreenshotQueue<AutomationScreenshot>? _screenshots;
    private AutomationScreenshotQueue<AutomationScreenshot> Screenshots => LazyInitializer.EnsureInitialized(ref _screenshots,
        () => new AutomationScreenshotQueue<AutomationScreenshot>(_stop.Token));
    private Task? _maintenance;
    private readonly object _admissionLock = new();
    private bool _accepting;
    internal AutomationOwnership Ownership => ownership;
    internal void Start()
    {
        lock (_admissionLock) _accepting = true;
        _maintenance ??= MaintainAsync();
    }
    internal void Suspend() { lock (_admissionLock) _accepting = false; }
    internal Task<IReadOnlyList<AutomationDevice>> DevicesAsync(CancellationToken token) => backend.GetDevicesAsync(token);
    internal Task<AutomationTarget> TargetAsync(string id, CancellationToken token) => backend.ResolveAsync(id, token);

    internal async Task<object> AcquireAsync(string id, string principal, string? token, int seconds, CancellationToken cancellation)
    {
        if (seconds is < 5 or > 300) throw new AutomationException("INVALID_DURATION", "Lease duration must be 5..300 seconds.", 422);
        var target = await backend.ResolveAsync(id, cancellation);
        Online(target);
        if (!target.Device.ControlAvailable) throw new AutomationException("CONTROL_NOT_AVAILABLE", "Enable a bound device control transport in Mirract first.", 503);
        AutomationOwnership.Lease? lease = null;
        await backend.ReserveAsync(target.PhysicalId, () =>
        {
            lock (_admissionLock)
            {
                if (!_accepting) throw new AutomationException("CONTROL_NOT_AVAILABLE", "The API server is stopping.", 503);
                lease = ownership.Acquire(target, principal, token, seconds);
            }
        }, cancellation);
        return new { sessionToken = lease!.Token, expiresAt = lease.ExpiresAt, geometry = lease.Target.Device.Geometry };
    }

    internal async Task ReleaseAsync(string id, string principal, string? token, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Resolve the original lease first. A disconnected source can already
        // have disappeared from the device list while its release is still due.
        var original = ownership.Snapshot().FirstOrDefault(l =>
            l.Target.Device.Id == id && l.Principal == principal && l.Token == token);
        if (original is not null)
        {
            await ReleaseLeaseAsync(original);
            return;
        }
        AutomationTarget target;
        try { target = await backend.ResolveAsync(id, cancellation); }
        catch (AutomationException e) when (e.Code == "DEVICE_NOT_FOUND" && ownership.WasReleased(id, principal, token))
        {
            return;
        }
        var lease = ownership.Snapshot().FirstOrDefault(l => l.PhysicalId == target.PhysicalId && l.Principal == principal && l.Token == token);
        if (lease is null)
        {
            if (token?.Length == 64 && !ownership.Snapshot().Any(l => l.PhysicalId == target.PhysicalId)) return;
            throw new AutomationException("CONTROL_LOCKED", "The control session does not belong to this client.");
        }
        await ReleaseLeaseAsync(lease);
    }

    internal async Task<object> InputAsync(string id, string principal, string? session, string action,
        AutomationInput request, CancellationToken cancellation)
    {
        var target = await backend.ResolveAsync(id, cancellation);
        Online(target);
        var lease = ownership.Require(target, principal, session);
        using var inputOwner = ownership.Use(lease);
        if (target.Device.Geometry.Version != lease.Target.Device.Geometry.Version ||
            (request.GeometryVersion is not null && request.GeometryVersion != target.Device.Geometry.Version))
            throw new AutomationException("GEOMETRY_CHANGED", "Refresh device geometry and acquire a new control session.");
        if (!await lease.Operation.WaitAsync(0, cancellation))
            throw new AutomationException("CONTROL_LOCKED", "Another input operation is in progress.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lease.Cancellation.Token, _stop.Token);
        var ct = linked.Token;
        bool Current() => ownership.IsCurrent(lease) && target.IsCurrent();
        (double X, double Y) Point(double? x, double? y) => CapturePoint(target.Device.Geometry, x, y);
        try
        {
            if (!Current()) throw new OperationCanceledException();
            if (action == "release-all")
            {
                try { await ReleaseContactsAsync(lease); }
                finally { await ClearHeldKeysAsync(lease); }
                return new { status = "dispatched" };
            }
            if (lease.Touch is not null && action != "key-up") await ReleaseContactsAsync(lease, expiredOnly: true);
            if (action is "touch-down" or "touch-move" or "touch-up" or "touch-batch")
                return await DispatchContactsAsync(lease, target, Current, action, request, ct);
            if (lease.Touch is not null && action != "key-up")
                throw new AutomationException("CONTROL_LOCKED", "Release all active touches before another operation.");
            if (action is "key" or "key-down" or "key-up" or "hotkey" or "shortcut")
                await KeyboardAsync(lease, target, action, request, Current, ct);
            else if (action is "pinch" or "rotate")
                await TwoFingerAsync(lease, target, action, request, Current, ct);
            else if (action == "text")
            {
                RequireNoHeldKeys(lease);
                Supported(target.Device.Capabilities.TextInput);
                ValidateText(request.Text);
                var gate = input.KeyboardGate(target.KeyboardRoute!);
                await gate.WaitAsync(ct);
                try { await target.Clipboard!("paste_text", request.Text, ct); }
                finally { gate.Release(); }
            }
            else
            {
                Supported(target.Device.Capabilities.Tap);
                var route = GestureRoute(lease, RequireTouchRoute(target, Current), action == "swipe-back");
                var geometry = target.Device.Geometry;
                var points = action switch
                {
                    "tap" or "double-tap" or "long-press" => new[] { Point(request.X, request.Y) },
                    "swipe-back" => [Point(.002 * geometry.Width, .5 * geometry.Height), Point(.7 * geometry.Width, .5 * geometry.Height)],
                    "scroll" when request.Dx is not null || request.Dy is not null =>
                        [Point(request.X, request.Y), Point(request.X + (request.Dx ?? 0), request.Y + (request.Dy ?? 0))],
                    "swipe" => [Point(request.X1, request.Y1), Point(request.X2, request.Y2)],
                    "touch-path" when request.Points is { Length: >= 2 and <= 256 } => request.Points.Select(p => Point(p?.X, p?.Y)).ToArray(),
                    _ => throw new AutomationException("INVALID_REQUEST", "Unknown action or invalid path (2..256 points required).", 400)
                };
                var tap = action is "tap" or "double-tap";
                var duration = tap ? .04 : request.Duration ?? (action is "scroll" or "swipe-back" ? .24 : (double?)null);
                if (duration is null || !double.IsFinite(duration.Value) || (!tap && duration is < .05 or > 10))
                    throw new AutomationException("INVALID_DURATION", "Duration must be 0.05..10 seconds.", 422);
                if (action is "swipe" or "scroll" && points[0] == points[^1])
                    throw new AutomationException("INVALID_COORDINATE", "A swipe must have different endpoints.", 422);
                var gesture = new TouchGesture(Guid.NewGuid(), action == "tap" ? MappedTouchAction.Tap :
                    action == "double-tap" ? MappedTouchAction.DoubleTap : action == "long-press" ? MappedTouchAction.LongPress : MappedTouchAction.Swipe,
                    points[0].X, points[0].Y, points[^1].X, points[^1].Y, (int)Math.Round(duration.Value * 1000),
                    Path: action == "touch-path" ? points : null);
                if (!await _gestures.ExecuteGestureAsync(gesture, route, ct))
                    throw new AutomationException("CONTROL_LOCKED", "The device touch budget is exhausted.");
            }
            if (!Current()) throw new OperationCanceledException();
            return new { status = "dispatched" };
        }
        catch (Exception error) when (error is System.IO.IOException or InvalidOperationException)
        { throw new AutomationException("INPUT_FAILED", "The input could not be dispatched; its effect may be unknown.", 500); }
        finally { lease.Operation.Release(); }
    }

    internal async Task<string> ClipboardAsync(string id, string principal, string? session,
        bool write, string? text, CancellationToken cancellation, bool image = false)
    {
        var target = await backend.ResolveAsync(id, cancellation);
        Online(target);
        Supported(write ? target.Device.Capabilities.ClipboardWrite : target.Device.Capabilities.ClipboardRead);
        if (image) Supported(target.Device.Capabilities.ClipboardImage);
        if (!write) return await target.Clipboard!(image ? "read_image" : "read_clipboard", null, cancellation) ?? "";
        if (!image) ValidateText(text);
        var lease = ownership.Require(target, principal, session);
        using var inputOwner = ownership.Use(lease);
        if (!await lease.Operation.WaitAsync(0, cancellation)) throw new AutomationException("CONTROL_LOCKED", "An input operation is in progress.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lease.Cancellation.Token, _stop.Token);
        try { return await target.Clipboard!(image ? "write_image" : "write_clipboard", text, linked.Token) ?? ""; }
        finally { lease.Operation.Release(); }
    }

    internal Task<AutomationScreenshot> ScreenshotAsync(string id, CancellationToken cancellation)
    {
        AutomationScreenshotTarget? firstTarget = null;
        return Screenshots.CaptureAsync(id, CaptureAsync, cancellation, frameWait: TimeSpan.FromMilliseconds(500));

        async Task<AutomationScreenshot?> CaptureAsync(CancellationToken token)
        {
            var started = Stopwatch.GetTimestamp();
            var target = await backend.ResolveScreenshotAsync(id, token).ConfigureAwait(false);
            try
            {
                if (!target.Online)
                    throw new AutomationException("DEVICE_NOT_CONNECTED", "The device is disconnected.", 503);
                firstTarget ??= target;
                if (!Equals(firstTarget.SessionIdentity, target.SessionIdentity))
                    throw new AutomationException("SCREENSHOT_UNAVAILABLE", "The capture session changed. Request a new screenshot.", 503);
                var frame = await target.Capture(token).ConfigureAwait(false);
                if (frame is null)
                {
                    if (!target.Active()) throw AutomationScreenshotQueue<AutomationScreenshot>.NoFrame();
                    return null;
                }
                token.ThrowIfCancellationRequested();
                var captured = Stopwatch.GetTimestamp();
                var png = FastPngEncoder.Encode(frame, token);
                if (target.GetCurrentGeometry(frame) is not { } geometry)
                    throw new AutomationException("SCREENSHOT_UNAVAILABLE", "The capture session changed. Request a new screenshot.", 503);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (elapsed >= 500)
                    DiagnosticLogger.Info("AutomationAPI", "screenshot_slow", ("device", AppLog.Device(target.SourceId)),
                        ("width", frame.Width), ("height", frame.Height),
                        ("readMs", (long)Stopwatch.GetElapsedTime(started, captured).TotalMilliseconds),
                        ("encodeMs", (long)Stopwatch.GetElapsedTime(captured).TotalMilliseconds));
                return new AutomationScreenshot(png, geometry);
            }
            catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or TimeoutException or
                System.Runtime.InteropServices.COMException)
            {
                DiagnosticLogger.Warning("AutomationAPI", "screenshot_failed", ("type", error.GetType().Name));
                throw new AutomationException("SCREENSHOT_UNAVAILABLE", "The current frame could not be captured. Wait for a new frame and retry.", 503);
            }
        }
    }

    private async Task MaintainAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
                await Task.WhenAll(ownership.Snapshot().Select(MaintainLeaseAsync));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task MaintainLeaseAsync(AutomationOwnership.Lease lease)
    {
        try
        {
            if (!ownership.IsCurrent(lease, allowUnknownGeometry: true)) await ReleaseLeaseAsync(lease);
            else if (lease.Touch is not null && await lease.Operation.WaitAsync(0))
            {
                using var inputOwner = ownership.Use(lease);
                try
                {
                    await ReleaseContactsAsync(lease, expiredOnly: true);
                }
                finally { lease.Operation.Release(); }
            }
        }
        catch (Exception error)
        {
            DiagnosticLogger.Warning("AutomationAPI", "lease_cleanup_failed", ("type", error.GetType().Name));
        }
    }
    private async Task ReleaseLeaseAsync(AutomationOwnership.Lease lease)
    {
        await lease.ReleaseGate.WaitAsync();
        try
        {
            if (!ownership.Snapshot().Contains(lease)) return;
            ownership.BeginRelease(lease);
            using var inputOwner = ownership.Use(lease);
            // Keep ownership closed when drain/release fails. A disconnected old
            // session is already revoked and must never release its replacement.
            if (!await lease.Operation.WaitAsync(TimeSpan.FromSeconds(2)))
                throw new AutomationException("CONTROL_NOT_AVAILABLE", "Input cleanup is still pending.", 503);
            try
            {
                var sessionCurrent = lease.Target.SessionCurrent ?? lease.Target.IsCurrent;
                try
                {
                    if (sessionCurrent()) await ReleaseContactsAsync(lease);
                }
                finally
                {
                    // A failed touch release must not strand a held key. Join the same
                    // write on retries, even if the old transport has since disconnected.
                    if (sessionCurrent() && lease.Target.KeyboardRoute is { } keyboard)
                        lease.KeyboardRelease ??= keyboard.SendAsync(0, [], null);
                    if (lease.KeyboardRelease is { } pending)
                    {
                        try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); }
                        catch (TimeoutException)
                        {
                            if (!pending.IsCompleted)
                                throw new AutomationException("CONTROL_NOT_AVAILABLE", "Keyboard cleanup is still pending.", 503);
                            try { await pending; }
                            catch { lease.KeyboardRelease = null; throw; }
                        }
                        catch { lease.KeyboardRelease = null; throw; }
                        lease.HeldKeys.Clear();
                    }
                }
                ownership.FinishRelease(lease);
            }
            finally { lease.Operation.Release(); }
        }
        finally { lease.ReleaseGate.Release(); }
    }
    internal async Task RevokeAllAsync()
    {
        await Task.WhenAll(ownership.Snapshot().Select(ReleaseLeaseAsync));
    }
    public async ValueTask DisposeAsync()
    {
        Suspend();
        _stop.Cancel();
        await RevokeAllAsync();
        if (_screenshots is { } screenshots)
        {
            try { await screenshots.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { DiagnosticLogger.Warning("AutomationAPI", "screenshot_shutdown", ("type", error.GetType().Name)); }
        }
        if (_maintenance is not null) await _maintenance;
    }
    private static void Online(AutomationTarget target)
    { if (!target.Device.Online) throw new AutomationException("DEVICE_NOT_CONNECTED", "The device is disconnected.", 503); }
    private static void Supported(bool supported)
    { if (!supported) throw new AutomationException("CAPABILITY_NOT_SUPPORTED", "This operation is not supported by the current connection.", 422); }
    private static void ValidateText(string? text)
    { if (text is null || Encoding.UTF8.GetByteCount(text) > 65536) throw new AutomationException("INVALID_REQUEST", "Text is required and must not exceed 64 KiB UTF-8.", 400); }
    private static (byte Modifier, byte Usage) ParseKey(string? name)
    {
        var key = name?.ToUpperInvariant();
        if (key is "CMD" or "COMMAND" or "META") return (8, 0);
        var vk = key switch
        {
            "ENTER" => 0x0D, "ESCAPE" => 0x1B, "TAB" => 9, "SPACE" => 0x20,
            "BACKSPACE" => 8, "DELETE" => 0x2E, "INSERT" => 0x2D,
            "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
            "SHIFT" => 0x10, "CTRL" => 0x11, "ALT" => 0x12,
            { Length: 1 } when char.IsAsciiLetterOrDigit(key[0]) => key[0],
            _ when key?.StartsWith('F') == true && int.TryParse(key.AsSpan(1), out var f) && f is >= 3 and <= 12 => 0x6F + f,
            _ => 0
        };
        if (!DeviceKeyMap.TryMapVirtualKey(vk, out var usage, out var modifier))
            throw new AutomationException("INVALID_REQUEST", "Unsupported key name.", 400);
        return (modifier, usage);
    }
}
