namespace IPhoneMirror.App.Services;

// Dispatcher-owned except CaptureSequence, which runs at transport event arrival.
// Retries resume on the UI thread so the Windows clipboard always uses STA.
internal sealed class ClipboardSyncState(
    Action<string> writeText,
    Func<uint> getSequence,
    Func<string, object, bool> isSourceCurrent,
    Action<string, string, Exception?> completed,
    Func<Task>? retryDelay = null,
    bool automaticSyncEnabled = true)
{
    // Our writes advance these tokens, including for events still queued on the
    // dispatcher; external copies leave older tokens invalidated.
    internal sealed class SequenceSnapshot(uint sequence, int policyVersion)
    {
        internal uint Sequence = sequence;
        internal int PolicyVersion { get; } = policyVersion;
    }

    private sealed class Update(object source, string text, SequenceSnapshot snapshot, bool selectedOnly)
    {
        internal readonly object Source = source;
        internal readonly string Text = text;
        internal readonly SequenceSnapshot Snapshot = snapshot;
        internal readonly bool SelectedOnly = selectedOnly;
        internal bool Applied;
        internal bool BusyReported;
        internal int Attempts;
    }

    private readonly Dictionary<string, Update> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sequenceLock = new();
    private readonly Dictionary<(object Source, long ReadId), SequenceSnapshot> _reads = [];
    // Queued callbacks and device caches own tokens. Weak references let us
    // rebase live arrivals without retaining a history of clipboard versions.
    private readonly List<WeakReference<SequenceSnapshot>> _snapshots = [];
    private string? _selectedDevice;
    private Task? _pump;
    private bool _stopped;
    private bool _automaticSyncEnabled = automaticSyncEnabled;
    private int _policyVersion;

    internal void SetAutomaticSyncEnabled(bool enabled)
    {
        lock (_sequenceLock)
        {
            if (_automaticSyncEnabled == enabled) return;
            _automaticSyncEnabled = enabled;
            _policyVersion++;
            _reads.Clear();
            _snapshots.Clear();
        }
        _latest.Clear();
    }

    internal void SelectDevice(string? device)
    {
        // Losing keyboard focus must not stop clipboard synchronization while
        // the user is pasting into another Windows application.
        if (string.IsNullOrWhiteSpace(device) || string.Equals(device, _selectedDevice, StringComparison.OrdinalIgnoreCase)) return;
        if (_selectedDevice is { } previous && _latest.TryGetValue(previous, out var update) && update.SelectedOnly)
            _latest.Remove(previous);
        _selectedDevice = device;
    }

    internal SequenceSnapshot CaptureSequence()
    {
        lock (_sequenceLock)
        {
            var sequence = getSequence();
            SequenceSnapshot? current = null;
            for (var i = _snapshots.Count - 1; i >= 0; i--)
            {
                if (!_snapshots[i].TryGetTarget(out var snapshot)) _snapshots.RemoveAt(i);
                else if (snapshot.Sequence == sequence) current = snapshot;
            }
            if (current is not null) return current;
            current = new SequenceSnapshot(sequence, _policyVersion);
            _snapshots.Add(new WeakReference<SequenceSnapshot>(current));
            return current;
        }
    }

    // Transport reader calls this before dispatching. A slow device PULL must
    // retain the Windows version from request time, not from reply time.
    internal SequenceSnapshot? CaptureReadEvent(object source, string eventName, long? readId)
    {
        lock (_sequenceLock)
        {
            if (_stopped || !_automaticSyncEnabled) return null;
            if (readId is not { } id)
                return eventName == "clipboard_text" ? CaptureSequence() : null;
            var key = (source, id);
            if (eventName == "clipboard_read_started")
                _reads[key] = CaptureSequence();
            else if (eventName == "clipboard_read_finished")
                _reads.Remove(key);
            else if (eventName == "clipboard_text" && _reads.Remove(key, out var snapshot))
                return snapshot;
            return null;
        }
    }

    internal void ForgetReads(object source)
    {
        lock (_sequenceLock)
        {
            foreach (var key in _reads.Keys.Where(key => ReferenceEquals(key.Source, source)).ToArray())
                _reads.Remove(key);
        }
    }

    internal void Observe(string device, object source, string? text, SequenceSnapshot snapshot, bool selectedOnly = false)
    {
        if (_stopped || snapshot.PolicyVersion != _policyVersion) return;
        if (selectedOnly && !string.Equals(device, _selectedDevice, StringComparison.OrdinalIgnoreCase)) return;
        // Empty/non-text contents cancel any older retry without clearing the
        // Windows clipboard. Keep them in the cache to recognize A -> empty -> A.
        _latest[device] = new Update(source, text ?? string.Empty, snapshot, selectedOnly);
    }

    internal Task FlushAsync()
    {
        if (_stopped) return Task.CompletedTask;
        if (_pump is { IsCompleted: false }) return _pump;
        return _pump = PumpAsync();
    }

    private async Task PumpAsync()
    {
        // Coalesce queued bridge events and recheck the device before writing.
        await Task.Yield();
        while (!_stopped && _selectedDevice is { } device &&
               _latest.TryGetValue(device, out var update) &&
               !update.Applied)
        {
            if (update.Text.Length == 0 ||
                !isSourceCurrent(device, update.Source))
            {
                // Empty text or a replacement bridge supersedes this update,
                // including when it was waiting for a busy clipboard.
                update.Applied = true;
                return;
            }
            try
            {
                // Do not hold the capture lock across OLE clipboard writes:
                // they can block/reenter, but arrival must sample promptly.
                var previousSequence = update.Snapshot.Sequence;
                if (getSequence() != previousSequence)
                {
                    update.Applied = true;
                    return;
                }
                update.Attempts++;
                writeText(update.Text);
                lock (_sequenceLock)
                {
                    var writtenSequence = getSequence();
                    for (var i = _snapshots.Count - 1; i >= 0; i--)
                    {
                        if (!_snapshots[i].TryGetTarget(out var snapshot)) _snapshots.RemoveAt(i);
                        else if (snapshot.Sequence == previousSequence)
                            snapshot.Sequence = writtenSequence;
                    }
                }
                update.Applied = true;
            }
            catch (Exception error)
            {
                if (error is not System.Runtime.InteropServices.ExternalException)
                {
                    update.Applied = true;
                    completed(device, update.Text, error);
                    return;
                }
                if (update.Attempts == 5)
                {
                    // A busy Windows clipboard can outlast one short retry
                    // burst. The phone only sends changes, so dropping this
                    // update would lose it until the user copies again.
                    update.Attempts = 0;
                    if (!update.BusyReported)
                    {
                        update.BusyReported = true;
                        completed(device, update.Text, error);
                    }
                    if (_stopped) return;
                    await (retryDelay?.Invoke() ?? Task.Delay(1000));
                }
                else
                    await (retryDelay?.Invoke() ?? Task.Delay(100 * update.Attempts));
                continue;
            }
            completed(device, update.Text, null);
        }
    }

    internal void Stop()
    {
        lock (_sequenceLock)
        {
            _stopped = true;
            _reads.Clear();
        }
        _latest.Clear();
        _selectedDevice = null;
    }
}
