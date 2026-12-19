using System.Threading.Channels;

namespace IPhoneMirror.App.Services.Automation;

// The capture owner publishes transitions even when the HTTP listener is off.
// Taking the snapshot and joining the stream under one lock leaves no event gap.
internal sealed class CaptureEvents
{
    internal sealed record Session(string DeviceId, Guid SessionId, DateTimeOffset StartedAt);
    internal sealed record Notification(long Id, string Name, object Data);
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Channel<Notification>> _listeners = [];
    private long _sequence;

    internal void SetStreaming(string source, bool streaming)
    {
        lock (_gate)
        {
            if (_active.ContainsKey(source) == streaming) return;
            var timestamp = DateTimeOffset.UtcNow;
            Session session;
            if (streaming)
            {
                session = new(AutomationDeviceId.Encode(source), Guid.NewGuid(), timestamp);
                _active.Add(source, session);
            }
            else
            {
                session = _active[source];
                _active.Remove(source);
            }
            var entry = new Notification(++_sequence, streaming ? "capture.started" : "capture.stopped",
                new { session.DeviceId, session.SessionId, timestamp });
            // Never block capture or silently skip transitions for a slow reader.
            foreach (var listener in _listeners)
                if (!listener.Writer.TryWrite(entry)) listener.Writer.TryComplete();
        }
    }

    internal Subscription Subscribe()
    {
        lock (_gate)
        {
            if (_listeners.Count >= 8)
                throw new AutomationException("RATE_LIMITED", "Too many capture event streams.", 429);
            var channel = Channel.CreateBounded<Notification>(64);
            channel.Writer.TryWrite(new(_sequence, "capture.snapshot",
                new { timestamp = DateTimeOffset.UtcNow, sessions = _active.Values.ToArray() }));
            _listeners.Add(channel);
            return new(this, channel);
        }
    }

    internal sealed class Subscription(CaptureEvents owner, Channel<Notification> channel) : IDisposable
    {
        internal ChannelReader<Notification> Reader => channel.Reader;

        public void Dispose()
        {
            lock (owner._gate) owner._listeners.Remove(channel);
            channel.Writer.TryComplete();
        }
    }
}
