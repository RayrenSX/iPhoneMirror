using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Localization;

namespace IPhoneMirror.App.Services;

internal readonly record struct WirelessReceiverStartResult(
    bool Started, string? Error, bool IsNewError);

internal sealed class WirelessReceiverController(
    NativeCore core, WirelessReceiverService? receiver = null)
{
    private readonly WirelessReceiverService _receiver = receiver ?? new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private static readonly TimeSpan StartupGracePeriod =
        TimeSpan.FromSeconds(15);
    private DateTime _automaticStartNotBeforeUtc;
    private DateTime _lastReceiverStartUtc;
    private bool _lastReceiverReachedReady;
    private WirelessReceiverBackend _lastStartedBackend =
        WirelessReceiverBackend.Original;
    private bool _automaticRestartBlocked;
    private WirelessReceiverBackend _backend = WirelessReceiverBackend.Original;

    internal string ReceiverName { get; set; } = WirelessReceiverConfiguration.DefaultReceiverName;
    internal int RaopPort { get; set; } = WirelessReceiverConfiguration.DefaultRaopPort;
    internal int AppliedRaopPort { get; private set; } = WirelessReceiverConfiguration.DefaultRaopPort;
    internal WirelessDisplayProfile ConfiguredProfile { get; set; } =
        WirelessReceiverConfiguration.DefaultDisplayProfile;
    internal WirelessReceiverBackend Backend
    {
        get => _backend;
        set => _backend = WirelessReceiverConfiguration.NormalizeBackend(value);
    }
    internal string AppliedReceiverName { get; private set; } =
        WirelessReceiverConfiguration.DefaultReceiverName;
    internal WirelessDisplayProfile AppliedProfile { get; private set; } =
        WirelessReceiverConfiguration.DefaultDisplayProfile;
    internal WirelessReceiverBackend AppliedBackend { get; private set; } =
        WirelessReceiverBackend.Original;
    internal bool Running { get; private set; }
    internal bool Ready { get; private set; }
    internal string? StartError { get; private set; }
    internal bool IsAvailable => _receiver.IsBackendAvailable(Backend);
    internal bool IsBackendAvailable(WirelessReceiverBackend backend) =>
        _receiver.IsBackendAvailable(backend);

    internal async Task<WirelessReceiverStartResult> EnsureStartedAsync(
        string? receiverName = null, WirelessDisplayProfile? displayProfile = null,
        WirelessReceiverBackend? backend = null, int? raopPort = null)
    {
        await _lifecycleGate.WaitAsync();
        try { return await EnsureStartedLockedAsync(receiverName, displayProfile, backend, raopPort); }
        finally { _lifecycleGate.Release(); }
    }

    // Keep the preflight, switch and recovery under the same lock as automatic starts.
    // A created process may exit before publishing its first ready status.
    internal async Task<WirelessReceiverStartResult> ApplyAndWaitAsync(
        string name, WirelessDisplayProfile profile, WirelessReceiverBackend backend, int port,
        CancellationToken token, Func<Task>? beforeRestart = null, Func<bool>? saveSettings = null)
    {
        await _lifecycleGate.WaitAsync(token);
        try
        {
            var wasRunning = core.GetWirelessReceiverStatus().Running;
            var previous = (ReceiverName, ConfiguredProfile, Backend, RaopPort);
            var restart = wasRunning && (AppliedBackend != backend || AppliedReceiverName != name ||
                !AppliedProfile.Matches(profile) || AppliedRaopPort != port);
            if (backend == WirelessReceiverBackend.Original &&
                (!wasRunning || AppliedBackend != backend || AppliedRaopPort != port) &&
                WirelessReceiverConfiguration.CheckRaopPortAvailability(port) is { } portError)
                return new(false, portError, true);
            if (restart)
            {
                var probe = await Task.Run(() => _receiver.ProbeRuntime(backend), token);
                token.ThrowIfCancellationRequested();
                if (!probe.Success)
                    return new(false, WirelessReceiverService.DescribeProbeFailure(probe), true);
            }
            if ((restart || !wasRunning) && beforeRestart is not null) await beforeRestart();
            if (restart) await StopLockedAsync();

            var accepted = false;
            try
            {
                token.ThrowIfCancellationRequested();
                var result = await StartAndWaitLockedAsync(name, profile, backend, port, token);
                if (!result.Started) return result;
                // Commit while the old configuration is still available for recovery.
                // A failed disk write must not leave a different receiver active.
                if (saveSettings?.Invoke() == false)
                    return new(false, LocalizationService.Get("WirelessBackendSettingsSaveFailed"), true);
                accepted = true;
                return result;
            }
            finally
            {
                if (!accepted && (restart || !wasRunning))
                {
                    if (Running || core.GetWirelessReceiverStatus().Running) await StopLockedAsync();
                    (ReceiverName, ConfiguredProfile, Backend, RaopPort) = previous;
                    if (restart)
                        await StartAndWaitLockedAsync(ReceiverName, ConfiguredProfile, Backend, RaopPort,
                            CancellationToken.None);
                }
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<WirelessReceiverStartResult> StartAndWaitLockedAsync(
        string name, WirelessDisplayProfile profile, WirelessReceiverBackend backend, int port,
        CancellationToken token)
    {
        var result = await EnsureStartedLockedAsync(name, profile, backend, port);
        token.ThrowIfCancellationRequested();
        if (!result.Started || Ready) return result;
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var confirmEngine = backend == WirelessReceiverBackend.UxPlay;
        while (true)
        {
            await Task.Delay(150, token);
            // Only observe this launch. Never spawn a replacement while waiting for Ready.
            var status = core.GetWirelessReceiverStatus();
            Running = status.Running;
            Ready = status.Ready;
            if (!Running) return StartupExit(backend);
            if (Ready)
            {
                // The UxPlay adapter signals Ready as soon as its child is created.
                // Check again for an engine that immediately rejected its arguments.
                if (confirmEngine)
                {
                    confirmEngine = false;
                    await Task.Delay(350, token);
                    continue;
                }
                MarkReady();
                return result;
            }
            if (wait.Elapsed >= StartupGracePeriod) return await StartupTimeoutAsync();
        }
    }

    private void MarkReady()
    {
        _lastReceiverReachedReady = true;
        StartError = null;
        _automaticRestartBlocked = false;
    }

    private WirelessReceiverStartResult StartupExit(WirelessReceiverBackend backend)
    {
        _automaticRestartBlocked = true;
        Ready = false;
        StartError = backend == WirelessReceiverBackend.UxPlay
            ? LocalizationService.Get("WirelessUxPlayStartupFailed")
            : LocalizationService.Get("WirelessOriginalStartupFailed");
        return new(false, StartError, true);
    }

    private async Task<WirelessReceiverStartResult> StartupTimeoutAsync()
    {
        await StopLockedAsync();
        _automaticRestartBlocked = true;
        StartError = LocalizationService.Get("WirelessStartupTimedOut");
        return new(false, StartError, true);
    }

    private async Task<WirelessReceiverStartResult> EnsureStartedLockedAsync(
        string? receiverName = null, WirelessDisplayProfile? displayProfile = null,
        WirelessReceiverBackend? backend = null, int? raopPort = null)
    {
        var selectedBackend = WirelessReceiverConfiguration.NormalizeBackend(
            backend ?? Backend);
        if (!_receiver.IsBackendAvailable(selectedBackend))
        {
            Running = Ready = false;
            StartError = null;
            return new(false, null, false);
        }

        var automaticStart = receiverName is null && displayProfile is null &&
            backend is null && raopPort is null;
        if (!automaticStart)
        {
            _automaticRestartBlocked = false;
            _automaticStartNotBeforeUtc = default;
        }
        var status = core.GetWirelessReceiverStatus();
        Running = status.Running;
        Ready = status.Ready;
        if (!Running && automaticStart && !_automaticRestartBlocked &&
            selectedBackend == _lastStartedBackend &&
            _lastReceiverStartUtc != default &&
            (!_lastReceiverReachedReady ||
             DateTime.UtcNow - _lastReceiverStartUtc < StartupGracePeriod))
        {
            // Both backends can exit after process creation. Keep startup
            // failures visible until a manual Apply, including when a slow
            // refresh did not observe the exit within the grace period.
            return StartupExit(selectedBackend);
        }
        if (Running)
        {
            if (Ready) MarkReady();
            else if (!_lastReceiverReachedReady && _lastReceiverStartUtc != default &&
                DateTime.UtcNow - _lastReceiverStartUtc >= StartupGracePeriod)
                return await StartupTimeoutAsync();
            return new(true, null, false);
        }
        if (automaticStart && _automaticRestartBlocked)
        {
            Running = Ready = false;
            return new(false, StartError, false);
        }
        if (automaticStart && DateTime.UtcNow < _automaticStartNotBeforeUtc)
        {
            Running = Ready = false;
            return new(false, StartError, false);
        }

        var hostPath = _receiver.GetExecutablePath(selectedBackend);
        if (hostPath is null) return new(false, null, false);
        var runtime = await Task.Run(() => _receiver.ProbeRuntime(selectedBackend, hostPath));
        if (!runtime.Success)
        {
            Running = Ready = false;
            var error = WirelessReceiverService.DescribeProbeFailure(runtime);
            var isNewRuntimeError = !string.Equals(StartError, error,
                StringComparison.Ordinal);
            StartError = error;
            _automaticStartNotBeforeUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            return new(false, error, isNewRuntimeError);
        }
        var sanitized = WirelessReceiverConfiguration.SanitizeReceiverName(receiverName ?? ReceiverName);
        var profile = displayProfile ?? ConfiguredProfile;
        var capability = WirelessReceiverConfiguration.ReceiverCapabilityFor(profile);
        var port = raopPort ?? RaopPort;
        if (selectedBackend == WirelessReceiverBackend.Original &&
            WirelessReceiverConfiguration.CheckRaopPortAvailability(port) is { } portError)
        {
            var isNewPortError = !string.Equals(StartError, portError, StringComparison.Ordinal);
            StartError = portError;
            _automaticStartNotBeforeUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            return new(false, portError, isNewPortError);
        }
        var launch = WirelessReceiverService.LaunchPaths(selectedBackend, hostPath);
        var started = await Task.Run(() => core.StartWirelessReceiver(sanitized, launch.Host,
            capability.Width, capability.Height, capability.FrameRate,
            selectedBackend == WirelessReceiverBackend.Original ? port : WirelessReceiverConfiguration.DefaultRaopPort,
            launch.Engine));
        DiagnosticLogger.Info("wireless", "receiver_capability",
            ("backend", selectedBackend.ToString()),
            ("quality_profile", profile.Id), ("capability_profile", capability.Id),
            ("width", capability.Width), ("height", capability.Height),
            ("fps", capability.FrameRate), ("started", started.Success));
        Running = started.Success;
        Ready = false;
        if (started.Success)
        {
            Backend = selectedBackend;
            AppliedBackend = selectedBackend;
            _lastStartedBackend = selectedBackend;
            _lastReceiverStartUtc = DateTime.UtcNow;
            _lastReceiverReachedReady = false;
            AppliedReceiverName = ReceiverName = sanitized;
            AppliedProfile = ConfiguredProfile = profile;
            RaopPort = port;
            AppliedRaopPort = port;
            // Retain the previous failure until a status probe confirms Ready.
            return new(true, null, false);
        }

        var isNewError = !string.Equals(StartError, started.Message, StringComparison.Ordinal);
        StartError = started.Message;
        _automaticStartNotBeforeUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        return new(false, started.Message, isNewError);
    }

    internal async Task StopAsync(TimeSpan automaticStartDelay = default)
    {
        await _lifecycleGate.WaitAsync();
        try { await StopLockedAsync(automaticStartDelay); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StopLockedAsync(TimeSpan automaticStartDelay = default)
    {
        try { await Task.Run(core.StopWirelessReceiver); }
        finally
        {
            _automaticStartNotBeforeUtc = DateTime.UtcNow + automaticStartDelay;
            _automaticRestartBlocked = false;
            _lastReceiverStartUtc = default;
            _lastReceiverReachedReady = false;
            Running = Ready = false;
            StartError = null;
        }
    }

    internal string GetStatusText()
    {
        if (!Running && !IsBackendAvailable(Backend))
            return LocalizationService.Format("WirelessBackendUnavailableFormat",
                WirelessReceiverConfiguration.GetBackendOption(Backend).Label);
        if (!Running && !string.IsNullOrWhiteSpace(StartError))
            return LocalizationService.Format("StartFailedFormat", StartError);
        if (!Running) return LocalizationService.Get("WirelessNotStarted");
        if (!Ready) return LocalizationService.Get("WirelessStarting");
        return LocalizationService.Format("WirelessRunningWithBackendFormat",
            WirelessReceiverConfiguration.GetBackendOption(AppliedBackend).Label,
            AppliedReceiverName);
    }
}
