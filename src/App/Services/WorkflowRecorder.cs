using System.Globalization;

namespace IPhoneMirror.App.Services;

// Coordinates are in the unrotated preview, before device calibration.
internal sealed class WorkflowRecorder(int capacity)
{
    private readonly List<(long Ms, double X, double Y)> _stroke = [];
    private long? _released;
    internal List<WorkflowStep> Steps { get; } = [];
    internal int Count { get; private set; }
    internal bool Full => Steps.Count >= capacity;
    internal string? ErrorKey { get; private set; }
    private bool Stop(string key)
    {
        _stroke.Clear();
        ErrorKey = key;
        return false;
    }
    internal bool Pressed => _stroke.Count != 0;

    internal void ResetContact() => _stroke.Clear();

    internal bool Sample(string action, double x, double y, long ms)
    {
        if (Full || ErrorKey != null) return false;
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            if (action != "up" || !Pressed) return false;
            (_, x, y) = _stroke[^1];
        }
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        if (action == "down")
        {
            _stroke.Clear();
            _stroke.Add((ms, x, y));
            return false;
        }
        if (!Pressed) return false;
        var start = _stroke[0];
        if (ms - start.Ms > 10000) return Stop("FlowRecordingTooLong");
        // Several pointer messages can share one clock tick. Keep the first
        // and last point of that tick, including an immediate reversal.
        if (_stroke.Count > 1 && ms == _stroke[^1].Ms && action == "move") _stroke[^1] = (ms, x, y);
        else _stroke.Add((ms, x, y));
        if (action != "up") return false;

        var duration = Math.Max(50, ms - start.Ms);
        var origin = FormattableString.Invariant($"{start.X * 100:0.##}, {start.Y * 100:0.##}");
        WorkflowStep step;
        if (_stroke.Any(p => Math.Abs(p.X - start.X) >= 0.008 || Math.Abs(p.Y - start.Y) >= 0.008))
        {
            step = new(WorkflowAction.Swipe, FormattableString.Invariant($"{origin}, {x * 100:0.##}, {y * 100:0.##}, {duration}"),
                Encode(start.Ms, ms));
        }
        else step = duration >= 350 ? new(WorkflowAction.LongPress, $"{origin}, {duration}") : new(WorkflowAction.Tap, origin);
        _stroke.Clear();
        // Do not record time spent reaching the first gesture or the Stop button.
        if (_released is long last && start.Ms - last <= 300 && step.Action == WorkflowAction.Tap &&
            Steps[^1].Action == WorkflowAction.Tap && Steps[^1].Gesture() is { } tap &&
            Math.Abs(tap.X - start.X) <= 0.02 && Math.Abs(tap.Y - start.Y) <= 0.02)
        {
            Steps[^1] = Steps[^1] with { Action = WorkflowAction.DoubleTap };
            _released = ms;
            return true;
        }
        if (_released is long previous && start.Ms - previous >= 180)
        {
            if (Steps.Count + 2 > capacity) return Stop("FlowRecordingFull");
            if (start.Ms - previous > 300000) return Stop("FlowRecordingTooLong");
            Steps.Add(new(WorkflowAction.Wait, ((start.Ms - previous) / 1000d).ToString("0.###", CultureInfo.InvariantCulture)));
        }
        Steps.Add(step);
        _released = ms;
        Count++;
        return true;
    }

    // The gesture executor interpolates uniformly in time. Resample irregular
    // mouse events so curves and pauses survive replay, even for a closed path.
    private string Encode(long start, long end)
    {
        var segments = Math.Clamp((int)((end - start) / 16), 2, 160);
        var samples = new string[segments - 1];
        var next = 1;
        var origin = _stroke[0];
        var hasExcursion = false;
        for (int i = 1; i < segments; i++)
        {
            var time = start + (end - start) * (double)i / segments;
            while (next < _stroke.Count - 1 && _stroke[next].Ms < time) next++;
            var a = _stroke[next - 1];
            var b = _stroke[next];
            var t = end == start ? 0.5 : (time - a.Ms) / Math.Max(1, b.Ms - a.Ms);
            var px = Math.Round((a.X + (b.X - a.X) * t) * 10000);
            var py = Math.Round((a.Y + (b.Y - a.Y) * t) * 10000);
            hasExcursion |= Math.Abs(px - origin.X * 10000) >= 1 || Math.Abs(py - origin.Y * 10000) >= 1;
            samples[i - 1] = FormattableString.Invariant($"{px},{py}");
        }
        // A short out-and-back motion between two samples must not turn
        // into a stationary press when the endpoints coincide.
        if (!hasExcursion && Math.Abs(_stroke[^1].X - origin.X) < 0.0001 && Math.Abs(_stroke[^1].Y - origin.Y) < 0.0001)
        {
            var peak = _stroke.MaxBy(p => Math.Max(Math.Abs(p.X - origin.X), Math.Abs(p.Y - origin.Y)));
            var index = (int)Math.Round((peak.Ms - start) * (double)segments / Math.Max(1, end - start)) - 1;
            samples[Math.Clamp(index, 0, samples.Length - 1)] =
                FormattableString.Invariant($"{Math.Round(peak.X * 10000)},{Math.Round(peak.Y * 10000)}");
        }
        return string.Join(';', samples);
    }

    internal static List<(double X, double Y)>? Decode(string trace, double x, double y, double endX, double endY)
    {
        if (trace.Length is 0 or > 1920) return null;
        var points = new List<(double X, double Y)> { (x, y) };
        foreach (var pair in trace.Split(';'))
        {
            if (points.Count >= 160 || pair.Split(',') is not [var a, var b] ||
                !uint.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var px) || px > 10000 ||
                !uint.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var py) || py > 10000) return null;
            points.Add((px / 10000d, py / 10000d));
        }
        if (endX == x && endY == y && !points.Any(p =>
            Math.Abs(p.X - x) > 0.00001 || Math.Abs(p.Y - y) > 0.00001)) return null;
        points.Add((endX, endY));
        return points;
    }
}

// All workflow windows and preview callbacks share the UI dispatcher.
internal sealed class WorkflowSessions
{
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<string, double, double>> _inputs = new(StringComparer.OrdinalIgnoreCase);

    internal bool Acquire(string? physicalId) => physicalId == null || _busy.Add(physicalId);
    internal void Release(string? physicalId)
    {
        if (physicalId != null) _busy.Remove(physicalId);
    }
    internal bool Recording(string device) => _inputs.ContainsKey(device);
    internal void Listen(string device, Action<string, double, double> callback) => _inputs.Add(device, callback);
    internal void Stop(string device) => _inputs.Remove(device);
    internal void Input(string device, string action, double x, double y)
    {
        if (_inputs.TryGetValue(device, out var sample)) sample(action, x, y);
    }
}
