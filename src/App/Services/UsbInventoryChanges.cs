using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

// Windows can announce a device before Apple Mobile Device exposes its metadata.
// Coalesce bursts and retry only while the requested change is still missing.
internal sealed class UsbInventoryChanges(TimeProvider clock)
{
    private readonly Dictionary<string, bool> _expected = new(StringComparer.OrdinalIgnoreCase);
    private long _lastChange;
    private int _attempts;
    private int _revision;

    internal int DueRevision => _expected.Count != 0 &&
        clock.GetElapsedTime(_lastChange) >= TimeSpan.FromSeconds(_attempts switch { 0 => 1, 1 => 4, _ => 10 })
        ? _revision : 0;

    internal void Signal(string path, bool arrived)
    {
        if (!path.StartsWith(@"\\?\USB#VID_05AC&PID_12", StringComparison.OrdinalIgnoreCase)) return;
        var parts = path.Split('#');
        if (parts.Length < 4 || parts[2].Length == 0) return;
        _expected[parts[2].Replace("-", "")] = arrived;
        _lastChange = clock.GetTimestamp();
        _attempts = 0;
        _revision++;
    }

    internal void Complete(int revision, IReadOnlyList<NativeDeviceInfo> devices)
    {
        if (revision == 0 || revision != _revision) return;
        if (++_attempts >= 3)
        {
            _expected.Clear();
            return;
        }
        foreach (var (serial, arrived) in _expected)
        {
            var found = devices.Any(d => d.UsbConnected != 0 &&
                string.Equals(d.Udid?.Replace("-", ""), serial, StringComparison.OrdinalIgnoreCase) &&
                (!arrived || d.State == ConnectionState.Ready));
            if (found == arrived) _expected.Remove(serial);
        }
    }
}
