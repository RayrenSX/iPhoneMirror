using System.Diagnostics;
using System.IO;

namespace IPhoneMirror.App.Services;

internal sealed class SingleInstanceCoordinator : IDisposable
{
    private const string MutexName = @"Local\IPhoneMirror.App.SingleInstance";
    private const string ShutdownEventName = @"Local\IPhoneMirror.App.SingleInstance.Shutdown";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _shutdownEvent;
    private readonly int _currentProcessId;
    private readonly int _currentSessionId;
    private readonly string _currentProcessName;
    private readonly string? _currentExecutablePath;
    private readonly DateTime _currentStartedAtUtc;
    private RegisteredWaitHandle? _shutdownRegistration;
    private bool _ownsPrimaryInstance;
    private bool _disposed;

    internal SingleInstanceCoordinator()
    {
        using var current = Process.GetCurrentProcess();
        _currentProcessId = current.Id;
        _currentSessionId = current.SessionId;
        _currentProcessName = current.ProcessName;
        _currentExecutablePath = TryGetExecutablePath(current) ??
            NormalizeExecutablePath(Environment.ProcessPath);
        _currentStartedAtUtc = TryGetStartTimeUtc(current) ?? DateTime.UtcNow;
        _mutex = new Mutex(false, MutexName);
        _shutdownEvent = new EventWaitHandle(
            false, EventResetMode.AutoReset, ShutdownEventName);
        _ownsPrimaryInstance = TryAcquireMutex(TimeSpan.Zero);
    }

    internal bool OwnsPrimaryInstance => _ownsPrimaryInstance;

    private (int Id, DateTime Started, string Path)? _displayedCopy;

    internal bool CanForceClose => _displayedCopy is not null;

    internal string RunningCopies()
    {
        var processes = FindOtherInstances();
        try
        {
            // Never offer to force-close an unidentified copy or a group.
            _displayedCopy = null;
            if (processes.Count == 1 && TryGetExecutablePath(processes[0]) is { } path &&
                TryGetStartTimeUtc(processes[0]) is { } started && started < _currentStartedAtUtc)
                _displayedCopy = (processes[0].Id, started, path);
            return string.Join(Environment.NewLine, processes.Select(process =>
                DescribeCopy(TryGetExecutablePath(process), process.Id)));
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal static string DescribeCopy(string? path, int processId)
    {
        if (string.IsNullOrWhiteSpace(path)) return $"PID {processId}";
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path).ProductVersion;
            var stamp = File.GetLastWriteTime(path);
            if (!string.IsNullOrWhiteSpace(version))
            {
                var separator = version.IndexOf('+');
                if (separator > 0 && version.Length > separator + 9)
                    version = version[..(separator + 9)];
                return $"{version}  ·  {stamp:yyyy-MM-dd HH:mm}{Environment.NewLine}{path}";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or ArgumentException) { }
        return path;
    }

    internal bool HasPreExistingInstance()
    {
        var processes = FindOtherInstances();
        try
        {
            return processes.Any(process =>
            {
                var startedAtUtc = TryGetStartTimeUtc(process);
                return startedAtUtc is null || startedAtUtc < _currentStartedAtUtc;
            });
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal void StartShutdownListener(Action shutdownRequested)
    {
        ArgumentNullException.ThrowIfNull(shutdownRequested);
        if (!_ownsPrimaryInstance || _shutdownRegistration is not null) return;

        _shutdownRegistration = ThreadPool.RegisterWaitForSingleObject(
            _shutdownEvent,
            (_, timedOut) =>
            {
                if (!timedOut) shutdownRequested();
            },
            null,
            Timeout.InfiniteTimeSpan,
            executeOnlyOnce: false);
    }

    internal bool TryAcquirePrimaryInstance(TimeSpan timeout) =>
        TryAcquireMutex(timeout);

    internal async Task<SingleInstanceCloseResult> CloseOtherInstancesAsync(
        TimeSpan timeout, bool requestShutdown, CancellationToken cancellation)
    {
        ThrowIfDisposed();
        cancellation.ThrowIfCancellationRequested();
        var processes = FindOtherInstances();
        try
        {
            if (requestShutdown)
            {
                // Send a single graceful request. Repeated WM_CLOSE messages
                // can interrupt an open save/discard prompt in the old copy.
                if (!_ownsPrimaryInstance) _shutdownEvent.Set();
                else
                    foreach (var process in processes)
                    {
                        try { if (!process.HasExited) process.CloseMainWindow(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
            }
            return await WaitForExitAsync(processes, timeout, cancellation);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal static async Task<SingleInstanceCloseResult> WaitForExitAsync(
        IReadOnlyList<Process> processes, TimeSpan timeout, CancellationToken cancellation)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var remaining = CountRemainingInstances(processes);
            if (remaining == 0 || elapsed.Elapsed >= timeout)
                return new SingleInstanceCloseResult(remaining == 0, remaining);
            await Task.Delay(120, cancellation).ConfigureAwait(false);
        }
    }

    // Only the separate destructive confirmation can reach this path.
    internal void ForceCloseDisplayedCopy()
    {
        ThrowIfDisposed();
        if (_displayedCopy is not { } expected) return;
        var processes = FindOtherInstances();
        try
        {
            if (processes.Count != 1 || processes[0].Id != expected.Id) return;
            var process = processes[0];
            // Hold the handle until termination, guarding against PID reuse.
            _ = process.SafeHandle;
            if (process.HasExited || TryGetStartTimeUtc(process) != expected.Started ||
                !IsSameExecutable(expected.Path, TryGetExecutablePath(process))) return;
            var info = FileVersionInfo.GetVersionInfo(expected.Path);
            if (info.ProductName == "Mirract" && info.OriginalFilename == "iPhoneMirror.dll")
                process.Kill();
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static int CountRemainingInstances(IEnumerable<Process> processes) =>
        processes.Count(process =>
        {
            try
            {
                process.Refresh();
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return true;
            }
            catch (NotSupportedException)
            {
                return true;
            }
        });

    private List<Process> FindOtherInstances()
    {
        var matches = new List<Process>();
        foreach (var process in Process.GetProcessesByName(_currentProcessName))
        {
            // Development and installed builds share the same executable name
            // and BLE identity but live in different directories. Treat them
            // as one application so both copies cannot advertise the same
            // Bluetooth HID device at once.
            if (process.Id != _currentProcessId &&
                TryGetSessionId(process) == _currentSessionId)
            {
                matches.Add(process);
            }
            else
            {
                process.Dispose();
            }
        }
        return matches;
    }

    internal static bool IsSameExecutable(string? expected, string? candidate)
    {
        var normalizedExpected = NormalizeExecutablePath(expected);
        var normalizedCandidate = NormalizeExecutablePath(candidate);
        return normalizedExpected is not null && normalizedCandidate is not null &&
            string.Equals(normalizedExpected, normalizedCandidate,
                StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetExecutablePath(Process process)
    {
        try { return NormalizeExecutablePath(process.MainModule?.FileName); }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static string? NormalizeExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or
                                           NotSupportedException or
                                           PathTooLongException)
        {
            return null;
        }
    }

    private static int TryGetSessionId(Process process)
    {
        try { return process.SessionId; }
        catch { return -1; }
    }

    private static DateTime? TryGetStartTimeUtc(Process process)
    {
        try { return process.StartTime.ToUniversalTime(); }
        catch { return null; }
    }

    private bool TryAcquireMutex(TimeSpan timeout)
    {
        if (_ownsPrimaryInstance) return true;
        try
        {
            _ownsPrimaryInstance = _mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            _ownsPrimaryInstance = true;
        }
        return _ownsPrimaryInstance;
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdownRegistration?.Unregister(null);
        _shutdownRegistration = null;
        _shutdownEvent.Dispose();
        if (_ownsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            _ownsPrimaryInstance = false;
        }
        _mutex.Dispose();
    }
}

internal readonly record struct SingleInstanceCloseResult(
    bool Succeeded, int RemainingInstanceCount);
