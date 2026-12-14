namespace IPhoneMirror.App.Services;

internal sealed class UsbAutoMirroring(TimeProvider clock)
{
    private static readonly int[] RetryDelaysInSeconds = [2, 4, 8, 15, 30];
    internal static int MaximumAttempts => 1 + RetryDelaysInSeconds.Length;
    private readonly Dictionary<string, AttemptState> _devices = new(StringComparer.OrdinalIgnoreCase);

    private sealed class AttemptState
    {
        internal int Attempts;
        internal bool StoppedByUser;
        internal long? LastAttempt;
        internal long? StreamingSince;
    }

    internal void Reset() => _devices.Clear();
    internal void Allow(string udid) => _devices.Remove(udid);
    internal void Stop(string udid) => Get(udid).StoppedByUser = true;

    internal void UpdateConnectedDevices(IEnumerable<string> udids)
    {
        var connected = udids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var udid in _devices.Keys.Where(udid => !connected.Contains(udid)).ToArray())
            _devices.Remove(udid);
    }

    internal bool CanRetry(string udid) =>
        !_devices.TryGetValue(udid, out var state) || !state.StoppedByUser && state.Attempts < MaximumAttempts;

    internal bool TryBegin(string udid)
    {
        if (!CanRetry(udid)) return false;
        var state = Get(udid);
        var now = clock.GetTimestamp();
        if (state.LastAttempt is { } previous &&
            clock.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(RetryDelaysInSeconds[state.Attempts - 1]))
            return false;
        state.LastAttempt = now;
        state.Attempts++;
        return true;
    }

    internal void RecordFailure(string udid)
    {
        if (!_devices.TryGetValue(udid, out var state) || state.Attempts == 0) return;
        state.LastAttempt = clock.GetTimestamp();
        state.StreamingSince = null;
    }

    internal void Observe(string udid, bool streaming)
    {
        if (!_devices.TryGetValue(udid, out var state) || state.Attempts == 0) return;
        var now = clock.GetTimestamp();
        if (!streaming)
        {
            if (state.StreamingSince is not null) state.LastAttempt = now;
            state.StreamingSince = null;
            return;
        }
        state.StreamingSince ??= now;
        if (clock.GetElapsedTime(state.StreamingSince.Value, now) >= TimeSpan.FromSeconds(10))
            Allow(udid);
    }

    private AttemptState Get(string udid)
    {
        if (!_devices.TryGetValue(udid, out var state))
            _devices[udid] = state = new AttemptState();
        return state;
    }
}
