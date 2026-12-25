using System.Diagnostics;
using Contact = IPhoneMirror.App.Services.Automation.AutomationOwnership.Contact;
using Lease = IPhoneMirror.App.Services.Automation.AutomationOwnership.Lease;

namespace IPhoneMirror.App.Services.Automation;

internal sealed partial class AutomationService
{
    private static (double X, double Y) CapturePoint(AutomationGeometry geometry, double? x, double? y)
    {
        if (geometry.Width == 0 || geometry.Height == 0 ||
            x is null || y is null || !double.IsFinite(x.Value) || !double.IsFinite(y.Value) ||
            x < 0 || y < 0 || x >= geometry.Width || y >= geometry.Height)
            throw new AutomationException("INVALID_COORDINATE", "Coordinates must lie inside the current capture frame.", 422);
        return (x.Value / geometry.Width, y.Value / geometry.Height);
    }

    private static TouchBatchRoute RequireTouchRoute(AutomationTarget target, Func<bool> current) =>
        target.TouchRoute(current) ?? throw new AutomationException("CONTROL_NOT_AVAILABLE", "The touch route is unavailable.", 503);

    // A composite gesture owns the operation gate for its entire lifetime. If its
    // final up fails, keep the same pointer available to background cleanup.
    private static MappedTouchRoute GestureRoute(Lease lease, TouchBatchRoute route, bool edge = false)
    {
        var contact = new Contact(route.NextPointerId(), edge);
        return new(route.Target, route.IsCurrent, async (phase, x, y, ct) =>
        {
            if (phase == "down")
            {
                lease.Touch = route;
                lease.Contacts.Add(contact.Id, contact);
            }
            contact.Position = (x, y);
            await route.SendAsync([new TouchPoint(contact.PointerId, phase, x, y) { EdgeSwipe = edge }], ct);
            if (phase == "up")
            {
                lease.Contacts.Remove(contact.Id);
                lease.Touch = null;
            }
        }, route.Transform);
    }

    private static async Task<object> DispatchContactsAsync(Lease lease, AutomationTarget target, Func<bool> current,
        string action, AutomationInput request, CancellationToken ct)
    {
        var capabilities = target.Device.Capabilities;
        var batch = action == "touch-batch";
        if (batch) Supported(capabilities.TouchBatch);
        AutomationTouch[] changes = batch
            ? request.Touches ?? []
            : [new(action["touch-".Length..], request.TouchId, request.X, request.Y)];
        if (changes.Length is < 1 or > CoreDeviceTouchProtocol.MaxSlots)
            throw new AutomationException("INVALID_REQUEST", "Provide 1..5 touch changes.", 400);

        // Resolve and validate the complete delta before changing the lease or sending any input.
        var route = lease.Touch;
        var ids = new string[changes.Length];
        var points = new TouchPoint[changes.Length];
        var additions = new List<Contact>();
        var releases = 0;
        for (var i = 0; i < changes.Length; ++i)
        {
            var change = changes[i];
            if (change?.Action is not ("down" or "move" or "up"))
                throw new AutomationException("INVALID_REQUEST", "Touch action must be down, move or up.", 400);
            Contact contact;
            if (change.Action == "down")
            {
                if (change.TouchId is not null)
                    throw new AutomationException("INVALID_REQUEST", "A down action generates its own touchId.", 400);
                Supported(capabilities.TouchDown);
                route ??= RequireTouchRoute(target, current);
                contact = new Contact(route.NextPointerId());
                additions.Add(contact);
            }
            else
            {
                if (change.TouchId is null || !lease.Contacts.TryGetValue(change.TouchId, out var existing) ||
                    Array.IndexOf(ids, change.TouchId, 0, i) >= 0)
                    throw new AutomationException("INVALID_REQUEST", "Unknown or duplicate touchId for this control session.", 400);
                contact = existing;
            }
            ids[i] = contact.Id;
            var position = contact.Position;
            if (change.Action == "up")
            {
                if (batch && (change.X is not null || change.Y is not null))
                    throw new AutomationException("INVALID_REQUEST", "An up action uses the last touch position.", 400);
                ++releases;
            }
            else
            {
                if (change.Action == "move") Supported(capabilities.TouchMove);
                var point = CapturePoint(target.Device.Geometry, change.X, change.Y);
                position = route!.Transform(point.X, point.Y);
                if (change.Action == "down") contact.Position = position;
            }
            points[i] = new(contact.PointerId, change.Action, position.X, position.Y);
        }
        if (lease.Contacts.Count + additions.Count - releases > capabilities.MaxTouchPoints)
            throw new AutomationException("CONTROL_LOCKED", "The maximum number of active touches has been reached.");

        // Free slots before allocating replacements. Reply IDs always follow request order.
        var frame = releases > 0 && additions.Count > 0
            ? points.OrderBy(p => p.Action != "up").ToArray() : points;
        ct.ThrowIfCancellationRequested();
        lease.Touch = route;
        foreach (var contact in additions) lease.Contacts.Add(contact.Id, contact);
        try
        {
            await route!.SendAsync(frame, ct);
            ct.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException();
        }
        catch
        {
            // A failed write can have reached the device. Lift all possible contacts
            // on the captured session, including unacknowledged downs.
            await ReleaseContactsAsync(lease);
            throw;
        }
        var deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
        for (var i = 0; i < points.Length; ++i)
        {
            var point = points[i];
            if (point.Action == "up") lease.Contacts.Remove(ids[i]);
            else
            {
                var contact = lease.Contacts[ids[i]];
                contact.Position = (point.NormalizedX, point.NormalizedY);
                contact.Deadline = deadline;
            }
        }
        if (lease.Contacts.Count == 0) lease.Touch = null;
        if (batch) return new { status = "dispatched", touchIds = ids };
        if (action == "touch-down") return new { status = "dispatched", touchId = ids[0] };
        return new { status = "dispatched" };
    }

    private static async Task ReleaseContactsAsync(Lease lease, bool expiredOnly = false)
    {
        if (lease.Touch is not { } route) return;
        var now = Stopwatch.GetTimestamp();
        var contacts = lease.Contacts.Values.Where(c => !expiredOnly || now >= c.Deadline).ToArray();
        if (contacts.Length == 0) return;
        foreach (var contact in contacts) contact.Deadline = 0;
        // After an ambiguous replacement write, old and prospective pointers
        // together may exceed the transport's per-frame limit.
        foreach (var group in contacts.Chunk(CoreDeviceTouchProtocol.MaxSlots))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await route.SendAsync(group.Select(c => new TouchPoint(c.PointerId, "up",
                c.Position.X, c.Position.Y) { EdgeSwipe = c.EdgeSwipe }).ToArray(), timeout.Token);
            foreach (var contact in group) lease.Contacts.Remove(contact.Id);
        }
        if (lease.Contacts.Count == 0) lease.Touch = null;
    }
}
