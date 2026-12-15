using IPhoneMirror.App.Localization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace IPhoneMirror.App.Services;

public sealed record BridgeEvent(string Event, string? Code, string? Message, string? Text = null,
    long? ClipboardReadId = null);

internal sealed class BridgeUserActionRequiredException(string code, string message)
    : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

public sealed record TouchPoint(
    [property: JsonPropertyName("pointerId")] int PointerId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("normalizedX")] double NormalizedX,
    [property: JsonPropertyName("normalizedY")] double NormalizedY)
{
    [JsonPropertyName("edgeSwipe")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EdgeSwipe { get; init; }
}

public sealed partial class DirectUsbInputBridge : IAsyncDisposable
{
    // A first-run Personalized DDI download, Apple TSS personalization, and
    // mount may consume the bridge's 180 second device timeout. A stale DDI
    // recovery can add one 30 second unmount and a second tunnel handshake.
    private static readonly TimeSpan InitialReadyTimeout = TimeSpan.FromSeconds(360);
    private Process? _process;
    private OwnedBridgeProcess? _ownedProcess;
    private StreamReader? _stdout;
    private StreamWriter? _stdin;
    private CancellationTokenSource _cts = new();
    private Task? _readerTask;
    private Task? _errorDrainTask;
    private TaskCompletionSource<bool>? _readySignal;
    private string? _requestedUdid;
    private bool _requestedWireless;
    private bool _allowsScreenStream;
    private ControlInputMode _inputMode;
    private string? _lastDiagnostic;
    private string? _lastFailureDiagnostic;
    private string? _lastErrorCode;
    private string? _lastStatusCode;
    private string? _lastStandardError;
    private long _readyGeneration;
    // Host lifetimes never repeat when a new child restarts its wire counter at 1.
    private long _wireGeneration;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    // Shared budget for mouse, keyboard gestures and physical touch, protected
    // by the writer lock. Recovery starts a fresh contact lifetime.
    private readonly HashSet<int> _touchContacts = [];
    private long _touchContactGeneration = -1;
    private long _sequence;
    private int _stopping;
    private int _terminalEventReceived;
    private string? _muxCheckpoint;
    private readonly CaptureMuxEndpointLease _captureMuxEndpoint = new();
    internal UsbMuxResumeContext? MuxResumeContext { get; set; }

    public bool IsReady { get; private set; }
    internal long InputGeneration => Interlocked.Read(ref _readyGeneration);
    public bool GateOpen { get; private set; }
    internal bool SupportsClipboardImages { get; private set; }
    public string? AuthMode { get; private set; }
    private bool _indigoKeyboard;
    internal bool SupportsPhysicalKeyboard => AuthMode != "indigo" || _indigoKeyboard;
    public string? Udid { get; private set; }
    public int RateHz { get; private set; }
    public string? LastDiagnostic => _lastFailureDiagnostic ?? _lastDiagnostic;
    public string? LastErrorCode => _lastErrorCode;

    public event Action<BridgeEvent>? OnEvent;

    public async Task StartAsync(
        string pythonExe = "python",
        string? bridgeScript = null,
        string? udid = null,
        int rateHz = 120,
        bool wireless = false,
        CancellationToken ct = default,
        (uint Width, uint Height) previewSize = default,
        bool allowScreenStream = false,
        ControlInputMode inputMode = ControlInputMode.Auto)
    {
        if (string.IsNullOrWhiteSpace(udid))
            throw new ArgumentException("Bridge transport requires an explicit Apple UDID.", nameof(udid));
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        Task ready;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_process is not null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeAlreadyStarted"));
            if (_cts.IsCancellationRequested)
            {
                _cts.Dispose();
                _cts = new CancellationTokenSource();
            }
            Interlocked.Exchange(ref _stopping, 0);
            Interlocked.Exchange(ref _terminalEventReceived, 0);
            AuthMode = null;
            SupportsNativeKeyboardVisibility = false;
            SupportsTouchDisplayPreview = false;
            IsReady = false;
            GateOpen = false;
            _lastStandardError = null;
            _lastErrorCode = null;
            _lastStatusCode = null;
            _lastDiagnostic = null;
            _lastFailureDiagnostic = null;
            _requestedUdid = udid;
            _requestedWireless = wireless;
            _inputMode = allowScreenStream ? ControlInputMode.Auto : inputMode;
            _allowsScreenStream = allowScreenStream || _inputMode == ControlInputMode.MediaStream;
            bridgeScript ??= Path.Combine(AppContext.BaseDirectory, "tools", "iUsbBridge.exe");
            var usePackagedBridge = string.Equals(Path.GetExtension(bridgeScript), ".exe",
                StringComparison.OrdinalIgnoreCase);
            if (usePackagedBridge &&
                !RuntimeBinaryIntegrity.VerifyUsbTouchBridgeRuntime(bridgeScript,
                    out var runtimeFailure))
            {
                _lastErrorCode = "bridge_runtime_invalid";
                _lastDiagnostic = runtimeFailure;
                _lastFailureDiagnostic = runtimeFailure;
                throw new InvalidOperationException(
                    LocalizationService.Format("TouchBridgeRuntimeIncompleteFormat", runtimeFailure));
            }
            var launchFile = usePackagedBridge ? bridgeScript : pythonExe;

            var psi = new ProcessStartInfo
            {
                FileName = launchFile,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(bridgeScript)) ?? AppContext.BaseDirectory,
                CreateNoWindow = true,
            };
            // libusb0.dll is published beside the main application, while the
            // PyInstaller bridge runs from tools\.  Python's ctypes loader does
            // not search the parent directory, so make every packaged runtime
            // location explicit for both fresh installs and overlay upgrades.
            var bridgeDirectory = Path.GetDirectoryName(Path.GetFullPath(bridgeScript))
                ?? AppContext.BaseDirectory;
            var applicationDirectory = AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var runtimeDirectories = new[]
            {
                applicationDirectory,
                bridgeDirectory,
                Path.Combine(bridgeDirectory, "_internal"),
            };
            var existingPath = psi.Environment.TryGetValue("PATH", out var path)
                ? path
                : Environment.GetEnvironmentVariable("PATH");
            var pathEntries = new List<string>(runtimeDirectories.Length + 1);
            foreach (var directory in runtimeDirectories)
            {
                if (!string.IsNullOrWhiteSpace(directory) &&
                    !pathEntries.Contains(directory, StringComparer.OrdinalIgnoreCase))
                    pathEntries.Add(directory);
            }
            if (!string.IsNullOrWhiteSpace(existingPath))
                pathEntries.Add(existingPath);
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, pathEntries);
            psi.Environment.Remove("IPHONE_MIRROR_USB_MUX_RESUME");
            if (!wireless && MuxResumeContext?.Take() is { } checkpoint)
                psi.Environment["IPHONE_MIRROR_USB_MUX_RESUME"] = checkpoint;
            if (!usePackagedBridge)
                psi.ArgumentList.Add(bridgeScript);
            psi.ArgumentList.Add(wireless ? "--wireless" : "--usb");
            if (allowScreenStream) psi.ArgumentList.Add("--coredevice-projection");
            else if (_inputMode != ControlInputMode.Auto && Enum.IsDefined(_inputMode))
            {
                psi.ArgumentList.Add("--input-mode");
                psi.ArgumentList.Add(_inputMode.ToString().ToLowerInvariant());
            }
            if (!NativeKeyboardVisible) psi.ArgumentList.Add("--hide-native-keyboard");
            psi.ArgumentList.Add("--rate-hz");
            psi.ArgumentList.Add(rateHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--udid");
            psi.ArgumentList.Add(udid);
            if (previewSize is { Width: > 0, Height: > 0 })
            {
                psi.ArgumentList.Add("--preview-size");
                psi.ArgumentList.Add(previewSize.Width.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add(previewSize.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (GetPersonalizedDdiDirectory() is { } ddiDirectory)
            {
                // Prefer the verified bundled Personalized DDI; an environment
                // override still allows operators to provide a different build.
                psi.ArgumentList.Add("--ddi-dir");
                psi.ArgumentList.Add(ddiDirectory);
            }

            ct.ThrowIfCancellationRequested();
            var ownedProcess = OwnedBridgeProcess.Start(psi);
            _ownedProcess = ownedProcess;
            var startedProcess = ownedProcess.Process;
            _process = startedProcess;
            _stdin = ownedProcess.Input;
            _stdout = ownedProcess.Output;

            _readySignal = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var output = _stdout;
            var readerToken = _cts.Token;
            _readerTask = Task.Run(() => ReadLoopAsync(startedProcess, output, readerToken));
            var bridgeProcessId = startedProcess.Id;
            _errorDrainTask = Task.Run(() => DrainErrorAsync(startedProcess, ownedProcess.Error, bridgeProcessId));
            startedProcess.EnableRaisingEvents = true;
            startedProcess.Exited += (_, _) => _ = HandleProcessExitAsync(startedProcess);
            if (startedProcess.HasExited)
                _ = HandleProcessExitAsync(startedProcess);

            ready = WaitForReadyAsync(ct);
        }
        finally { _lifecycleLock.Release(); }
        await ready.ConfigureAwait(false);
    }

    private static string? GetPersonalizedDdiDirectory()
    {
        var bundledDirectory = Path.Combine(
            AppContext.BaseDirectory, "tools", "ddi", "Xcode_iOS_DDI_Personalized");
        if (HasCompletePersonalizedDdiBundle(bundledDirectory))
            return bundledDirectory;
        // The bridge owns fallback ordering: bundled image first, then the
        // IPHONE_MIRROR_DDI_DIR environment override, then GitHub download.
        // Do not pass the environment path here or it would bypass the bundle.
        return null;
    }

    private static bool HasCompletePersonalizedDdiBundle(string directory)
    {
        if (!Directory.Exists(directory)) return false;
        foreach (var fileName in new[]
                 { "Image.dmg", "BuildManifest.plist", "Image.trustcache" })
        {
            try
            {
                var filePath = Path.Combine(directory, fileName);
                if (fileName == "Image.trustcache" && !File.Exists(filePath))
                    filePath = Path.Combine(directory, "Image.dmg.trustcache");
                if (new FileInfo(filePath).Length <= 0)
                    return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        return true;
    }

    public async Task SendTouchBatchAsync(IReadOnlyList<TouchPoint> points, long timestampNs,
        long sequence, CancellationToken ct = default, Func<bool>? canSend = null,
        long? expectedGeneration = null, bool requireAllContacts = false)
    {
        var generation = Interlocked.Read(ref _readyGeneration);
        var wireGeneration = Interlocked.Read(ref _wireGeneration);
        if (!IsReady || _stdin is null)
            throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));

        if (points.Count == 0 || points.Count > CoreDeviceTouchProtocol.MaxSlots)
            throw new ArgumentOutOfRangeException(nameof(points), LocalizationService.Get("TouchBridgeInvalidBatch"));
        if (points.Count != 1 && points.Any(point => point.EdgeSwipe))
            throw new ArgumentException("An edge swipe requires a single-point batch.", nameof(points));
        if (points.Select(point => point.PointerId).Distinct().Count() != points.Count ||
            points.Any(point => point.Action is not ("down" or "move" or "up")))
            throw new ArgumentException("Touch batches require unique IDs and down/move/up actions.", nameof(points));
        foreach (var point in points)
        {
            if (point.PointerId < 0)
                throw new ArgumentOutOfRangeException(nameof(points), LocalizationService.Get("TouchBridgeInvalidPointId"));
            if (!CoreDeviceTouchProtocol.IsNormalizedCoordinate(point.NormalizedX) ||
                !CoreDeviceTouchProtocol.IsNormalizedCoordinate(point.NormalizedY))
                throw new ArgumentOutOfRangeException(nameof(points), LocalizationService.Get("TouchBridgeInvalidCoordinates"));
        }
        await _sendLock.WaitAsync(ct);
        try
        {
            using var inputAdmission = InputAdmission?.Invoke();
            if (expectedGeneration is { } expected && expected != Interlocked.Read(ref _readyGeneration))
                throw new OperationCanceledException();
            // Pure releases must pass after focus loss. A queued contact or
            // movement belongs to the focus snapshot that created it.
            if (points.Any(point => point.Action != "up") && canSend?.Invoke() == false) return;
            // Recovery may close the gate while this packet waits for the writer.
            if (generation != Interlocked.Read(ref _readyGeneration)) return;
            if (!IsReady || _stdin is null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
            if (_touchContactGeneration != generation)
            {
                _touchContacts.Clear();
                _touchContactGeneration = generation;
            }
            var contacts = new HashSet<int>(_touchContacts);
            var accepted = new List<TouchPoint>(points.Count);
            foreach (var point in points)
            {
                if (point.Action == "down")
                {
                    if (!contacts.Contains(point.PointerId) && contacts.Count >= CoreDeviceTouchProtocol.MaxSlots)
                        continue;
                    contacts.Add(point.PointerId);
                }
                else if (point.Action == "move" && !contacts.Contains(point.PointerId)) continue;
                else if (point.Action == "up") contacts.Remove(point.PointerId);
                accepted.Add(point);
            }
            if (requireAllContacts && accepted.Count != points.Count)
                throw new InvalidOperationException("Insufficient free touch contacts for this gesture.");
            if (accepted.Count == 0) return;
            var frameSequence = NextSequence();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = CoreDeviceTouchProtocol.MessageSchema,
                    generation = wireGeneration,
                    kind = CoreDeviceTouchProtocol.MessageKind,
                    seq = frameSequence,
                    timestampNs,
                    points = accepted,
                });
            await WriteFrameAsync(bytes, ct);
            _touchContacts.Clear();
            _touchContacts.UnionWith(contacts);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task TouchDownAsync(int pointerId, double normalizedX, double normalizedY, CancellationToken ct = default)
    {
        await SendTouchBatchAsync(new[] { new TouchPoint(pointerId, "down", normalizedX, normalizedY) }, DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(), NextSequence(), ct);
    }

    public async Task TouchMoveAsync(int pointerId, double normalizedX, double normalizedY, CancellationToken ct = default)
    {
        await SendTouchBatchAsync(new[] { new TouchPoint(pointerId, "move", normalizedX, normalizedY) }, DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(), NextSequence(), ct);
    }

    public async Task TouchUpAsync(int pointerId, double normalizedX, double normalizedY, CancellationToken ct = default)
    {
        await SendTouchBatchAsync(new[] { new TouchPoint(pointerId, "up", normalizedX, normalizedY) }, DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(), NextSequence(), ct);
    }

    private long NextSequence() => Interlocked.Increment(ref _sequence);

    // Called only under _sendLock. Cancellation may reject a frame before its
    // first byte, but must not leave a length prefix without its JSON payload.
    private async Task WriteFrameAsync(byte[] payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frame = new byte[sizeof(uint) + payload.Length];
        BitConverter.TryWriteBytes(frame.AsSpan(0, sizeof(uint)), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(sizeof(uint)));
        ct.ThrowIfCancellationRequested();
        var stdin = _stdin ?? throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
        try
        {
            // The caller can cancel after this point; finish the current frame
            // before its cleanup release is allowed to acquire the writer lock.
            using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await stdin.BaseStream.WriteAsync(frame, writeTimeout.Token);
            await stdin.BaseStream.FlushAsync(writeTimeout.Token);
        }
        catch
        {
            // An I/O error can have written only part of a frame. Closing the
            // pipe prevents later input from being parsed as its missing bytes.
            IsReady = false;
            GateOpen = false;
            try { stdin.Close(); } catch { }
            throw;
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycleLock.Release(); }
    }

    private async Task StopCoreAsync()
    {
        var gracefulExit = TimeSpan.FromSeconds(AuthMode == "mediastream" ? 12 : 8);
        Interlocked.Exchange(ref _stopping, 1);
        _readySignal?.TrySetCanceled();
        IsReady = false;
        GateOpen = false;
        Interlocked.Increment(ref _readyGeneration);
        CancelDeviceHub();
        CancelNativeKeyboard();
        // Closing stdin ends the bridge's input loop and lets its teardown run:
        // releasing all touch points, closing the CoreDevice tunnel, and
        // releasing the claimed usbmux interface. Killing the process instead
        // leaves that interface to asynchronous PnP cleanup, which races the
        // capture teardown that follows and can force iOS to re-prompt for
        // trust. Give the graceful exit a bounded window before killing.
        try { _stdin?.Close(); } catch { }
        var graceTimer = Stopwatch.StartNew();
        if (_process is { HasExited: false })
        {
            try
            {
                using var gracePeriod = new CancellationTokenSource(gracefulExit);
                await _process.WaitForExitAsync(gracePeriod.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        }
        // A launcher exit does not prove its interpreter released USB. The
        // job includes every descendant, assigned before the first instruction.
        if (_ownedProcess is { } ownedProcess)
            await ownedProcess.RetireAsync(gracefulExit - graceTimer.Elapsed)
                .ConfigureAwait(false);
        var reader = _readerTask;
        var errorDrain = _errorDrainTask;
        if (reader is not null || errorDrain is not null)
        {
            var tasks = new[] { reader, errorDrain }.Where(task => task is not null)
                .Cast<Task>().ToArray();
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* Process termination must not block UI teardown. */ }
        }
        _cts.Cancel();
        if (_ownedProcess is { WasForced: false } &&
            _process is { HasExited: true, ExitCode: 0 } && _muxCheckpoint is { } checkpoint)
            MuxResumeContext?.Save(checkpoint);
        _muxCheckpoint = null;
        _captureMuxEndpoint.Dispose();
        try { _ownedProcess?.Dispose(); } catch { }
        _ownedProcess = null;
        try { _process?.Dispose(); } catch { }
        _stdin = null;
        _stdout = null;
        _process = null;
        _readySignal = null;
        IsReady = false;
        GateOpen = false;
        AuthMode = null;
    }

    private async Task ReadLoopAsync(Process process, StreamReader output, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try { line = await output.ReadLineAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                if (line is null || !ReferenceEquals(_process, process)) break;
                HandleLine(line);
            }
        }
        finally
        {
            if (ReferenceEquals(_process, process) && !ct.IsCancellationRequested && Volatile.Read(ref _stopping) == 0 &&
                Interlocked.Exchange(ref _terminalEventReceived, 1) == 0)
            {
                IsReady = false;
                GateOpen = false;
                _lastErrorCode = "bridge_output_closed";
                OnEvent?.Invoke(new BridgeEvent("error", _lastErrorCode,
                    LocalizationService.Get("TouchBridgeOutputDisconnected")));
            }
            if (ReferenceEquals(_process, process) && !IsReady)
            {
                CancelNativeKeyboard();
                _readySignal?.TrySetException(new InvalidOperationException(
                    LocalizationService.Get("TouchBridgeOutputClosed")));
            }
        }
    }

    private void HandleLine(string line)
    {
        _lastDiagnostic = "bridge_event";
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var evt = root.GetProperty("event").GetString();
            if (evt is not ("clipboard_text" or "clipboard_result" or "hub_result")) _lastDiagnostic = line;
            switch (evt)
            {
                case "hub_result":
                    CompleteDeviceHub(root);
                    break;
                case "native_keyboard_result":
                    CompleteNativeKeyboard(root);
                    break;
                case "clipboard_result":
                    CompleteAutomationClipboard(root);
                    break;
                case "capture_mux_checkpoint":
                    if (!_requestedWireless && Volatile.Read(ref _stopping) != 0 &&
                        root.TryGetProperty("state", out var checkpoint) &&
                        checkpoint.ValueKind == JsonValueKind.Object &&
                        checkpoint.GetRawText().Length <= 2048)
                        _muxCheckpoint = checkpoint.GetRawText();
                    break;
                case "status":
                    var statusCode = root.TryGetProperty("code", out var c) ? c.GetString() : null;
                    if (statusCode == "capture_mux_ready" && !_requestedWireless &&
                        Volatile.Read(ref _stopping) == 0 && root.TryGetProperty("address", out var muxAddress))
                        _captureMuxEndpoint.Publish(_requestedUdid, muxAddress.GetString());
                    if (statusCode != "terminated") _lastStatusCode = statusCode;
                    if (statusCode == "recovery_triggered")
                    {
                        IsReady = false;
                        GateOpen = false;
                        CancelNativeKeyboard();
                    }
                    if (string.Equals(statusCode, "terminated", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Exchange(ref _terminalEventReceived, 1);
                        IsReady = false;
                        GateOpen = false;
                        CancelNativeKeyboard();
                    }
                    OnEvent?.Invoke(new BridgeEvent("status",
                        statusCode, root.TryGetProperty("message", out var sm) ? sm.GetString() : null));
                    break;
                case "ready":
                    if (Volatile.Read(ref _stopping) != 0) return;
                    if (!root.TryGetProperty("protocol", out var protocol) ||
                        protocol.ValueKind != JsonValueKind.Number ||
                        !protocol.TryGetInt32(out var protocolVersion) ||
                        protocolVersion != CoreDeviceTouchProtocol.ProtocolVersion)
                    {
                        RejectReady("bridge_transport_mismatch", LocalizationService.Get("TouchBridgeInvalidOutput"));
                        return;
                    }
                    // Older protocol-2 bridges omitted generation. Preserve
                    // that compatibility, but reject a malformed advertised
                    // generation rather than sending frames the child drops.
                    long readyWireGeneration = 0;
                    if (root.TryGetProperty("generation", out var generation) &&
                        (generation.ValueKind != JsonValueKind.Number ||
                         !generation.TryGetInt64(out readyWireGeneration) || readyWireGeneration <= 0))
                    {
                        RejectReady("bridge_transport_mismatch", LocalizationService.Get("TouchBridgeInvalidOutput"));
                        return;
                    }
                    var readyUdid = root.TryGetProperty("udid", out var u) ? u.GetString() : null;
                    var transport = root.TryGetProperty("transport", out var t) ? t.GetString() : null;
                    if (!AppleDeviceIdentity.Matches(readyUdid, _requestedUdid))
                    {
                        RejectReady("device_identity_mismatch", LocalizationService.Format("TouchBridgeTargetMismatchFormat", _requestedUdid, readyUdid ?? LocalizationService.Get("Unavailable")));
                        return;
                    }
                    var expectedTransport = _requestedWireless ? "wireless" : "usb";
                    if (!string.Equals(transport, expectedTransport,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        RejectReady("bridge_transport_mismatch", LocalizationService.Format("TouchBridgeTransportMismatchFormat", expectedTransport, transport));
                        return;
                    }
                    SupportsAutomationClipboard = root.TryGetProperty("capabilities", out var caps) &&
                        caps.ValueKind == JsonValueKind.Array && caps.EnumerateArray().Any(c =>
                            c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.clipboard.rpc.v1");
                    SupportsClipboardImages = caps.ValueKind == JsonValueKind.Array && caps.EnumerateArray().Any(c =>
                        c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.clipboard.image.v1");
                    _indigoKeyboard = caps.ValueKind == JsonValueKind.Array && caps.EnumerateArray().Any(c =>
                        c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.usb_keyboard.v1");
                    SupportsTouchDisplayPreview = caps.ValueKind == JsonValueKind.Array && caps.EnumerateArray().Any(c =>
                        c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.touch_display_preview.v1");
                    Udid = _requestedUdid;
                    SupportsDeviceHub = root.TryGetProperty("capabilities", out var hubCaps) &&
                        hubCaps.ValueKind == JsonValueKind.Array && hubCaps.EnumerateArray().Any(c =>
                            c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.hub.rpc.v1");
                    SupportsNativeKeyboardVisibility = root.TryGetProperty("capabilities", out var keyboardCaps) &&
                        keyboardCaps.ValueKind == JsonValueKind.Array && keyboardCaps.EnumerateArray().Any(c =>
                            c.ValueKind == JsonValueKind.String && c.GetString() == "iphoneMirror.native_keyboard.v1") &&
                        root.TryGetProperty("nativeKeyboardSupported", out var keyboardSupported) &&
                        keyboardSupported.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("nativeKeyboardVisible", out var keyboardVisible) &&
                        keyboardVisible.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        NativeKeyboardVisible = keyboardVisible.GetBoolean();
                    RateHz = root.TryGetProperty("rateHz", out var r) ? r.GetInt32() : 0;
                    GateOpen = root.TryGetProperty("gateOpen", out var g) && g.GetBoolean();
                    AuthMode = root.TryGetProperty("authMode", out var am)
                        ? am.GetString() : null;
                    if (!_allowsScreenStream && string.Equals(AuthMode, "mediastream", StringComparison.OrdinalIgnoreCase))
                    {
                        RejectReady("bridge_screen_stream_not_allowed", LocalizationService.Get("TouchBridgeInvalidOutput"));
                        return;
                    }
                    if (_inputMode == ControlInputMode.Direct && AuthMode != "direct")
                    {
                        RejectReady("direct_hid_unavailable", LocalizationService.Get("ControlInputDirectUnavailable"));
                        return;
                    }
                    if (!GateOpen)
                    {
                        IsReady = false;
                        _lastErrorCode = "remote_control_gate_unavailable";
                        var gateMessage =
                            LocalizationService.Get("TouchBridgeAuthenticationRequired");
                        OnEvent?.Invoke(new BridgeEvent("error", _lastErrorCode, gateMessage));
                        _readySignal?.TrySetException(CreateStartupException(gateMessage));
                        return;
                    }
                    Interlocked.Exchange(ref _wireGeneration, readyWireGeneration);
                    Interlocked.Increment(ref _readyGeneration);
                    IsReady = true;
                    Interlocked.Exchange(ref _terminalEventReceived, 0);
                    _lastErrorCode = null;
                    _lastFailureDiagnostic = null;
                    OnEvent?.Invoke(new BridgeEvent("ready", null, "gate_open"));
                    _readySignal?.TrySetResult(true);
                    break;
                case "warning":
                    OnEvent?.Invoke(new BridgeEvent("warning",
                        root.TryGetProperty("code", out var wc) ? wc.GetString() : null,
                        root.TryGetProperty("message", out var m) ? m.GetString() : null));
                    break;
                case "clipboard_read_started":
                case "clipboard_read_finished":
                case "clipboard_text":
                    OnEvent?.Invoke(new BridgeEvent(evt, null, null,
                        root.TryGetProperty("text", out var ct) ? ct.GetString() : null,
                        root.TryGetProperty("readId", out var readId) ? readId.GetInt64() : null));
                    break;
                case "user_action_required":
                    Interlocked.Exchange(ref _terminalEventReceived, 1);
                    IsReady = false;
                    GateOpen = false;
                    CancelNativeKeyboard();
                    var actionCode = root.GetProperty("code").GetString()!;
                    var actionMessage = root.GetProperty("message").GetString()!;
                    OnEvent?.Invoke(new BridgeEvent(evt, actionCode, actionMessage));
                    _readySignal?.TrySetException(new BridgeUserActionRequiredException(actionCode, actionMessage));
                    break;
                case "error":
                    _lastFailureDiagnostic = line;
                    Interlocked.Exchange(ref _terminalEventReceived, 1);
                    IsReady = false;
                    GateOpen = false;
                    CancelNativeKeyboard();
                    _lastErrorCode = root.TryGetProperty("code", out var ec)
                        ? ec.GetString() : null;
                    var message = root.TryGetProperty("message", out var em)
                        ? em.GetString() : null;
                    OnEvent?.Invoke(new BridgeEvent("error",
                        _lastErrorCode, message));
                    _readySignal?.TrySetException(CreateStartupException(
                        LocalizationService.Get("TouchBridgeReportedError"), message));
                    break;
            }
        }
        catch
        {
            RejectReady("bridge_invalid_output", LocalizationService.Get("TouchBridgeInvalidOutput"));
        }
    }

    private void RejectReady(string code, string message)
    {
        _lastFailureDiagnostic = message;
        IsReady = false;
        GateOpen = false;
        CancelNativeKeyboard();
        _lastErrorCode = code;
        Interlocked.Exchange(ref _terminalEventReceived, 1);
        _readySignal?.TrySetException(CreateStartupException(message));
        OnEvent?.Invoke(new BridgeEvent("error", code, message));
    }

    private async Task WaitForReadyAsync(CancellationToken ct)
    {
        var readySignal = _readySignal ?? throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotStarted"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(InitialReadyTimeout);
        try { await readySignal.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            _lastErrorCode ??= _lastStatusCode switch
            {
                "personalizing_developer_image" => "developer_image_tss_timeout",
                "uploading_developer_image" => "developer_image_upload_timeout",
                "testing_developer_image_sources" or "downloading_developer_image" => "developer_image_download_timeout",
                "checking_developer_environment" => "developer_mode_check_timeout",
                "mounting_developer_image" or "activating_developer_image" or
                    "remounting_developer_image" or "checking_developer_image_ticket" or
                    "verifying_developer_image" or "switching_developer_image" => "developer_image_prepare_timeout",
                _ => "bridge_start_timeout",
            };
            throw new TimeoutException(LocalizationService.Format("TouchBridgeTimeoutFormat", InitialReadyTimeout.TotalSeconds, _lastDiagnostic ?? LocalizationService.Get("ReverseControlNoDetail")));
        }
    }

    public async Task SendKeyboardAsync(IReadOnlyCollection<byte> usages,
        CancellationToken ct = default, Func<bool>? canSend = null, bool releaseAll = false)
    {
        if (!SupportsPhysicalKeyboard) return;
        var generation = Interlocked.Read(ref _readyGeneration);
        var wireGeneration = Interlocked.Read(ref _wireGeneration);
        if (!IsReady || _stdin is null)
            throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
        if (usages.Count > CoreDeviceTouchProtocol.MaxKeyboardUsages)
            throw new ArgumentOutOfRangeException(nameof(usages));
        // System.Text.Json encodes byte[] as a base64 string. The bridge
        // protocol requires a JSON numeric array (for example [4] or []), so
        // widen the usages before serialization instead of passing byte[].
        var normalized = usages.Distinct().OrderBy(value => value)
            .Select(value => (int)value).ToArray();
        await _sendLock.WaitAsync(ct);
        try
        {
            using var inputAdmission = InputAdmission?.Invoke();
            // The caller supplies a session-only guard for cleanup and an
            // ownership/focus guard for ordinary down/up reports. Stale empty
            // reports must not release keys belonging to a replacement owner.
            if (canSend?.Invoke() == false) return;
            // Recovery may close the gate while this packet waits for the writer.
            if (generation != Interlocked.Read(ref _readyGeneration)) return;
            if (!IsReady || _stdin is null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
            var frame = new
            {
                schema = CoreDeviceTouchProtocol.MessageSchema,
                generation = wireGeneration,
                kind = CoreDeviceTouchProtocol.KeyboardMessageKind,
                releaseAll,
                seq = NextSequence(),
                timestampNs = DateTimeOffset.UtcNow.ToUnixTimeNanoseconds(),
                usages = normalized,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            await WriteFrameAsync(bytes, ct);
        }
        finally { _sendLock.Release(); }
    }

    public async Task SendButtonAsync(ushort usagePage, ushort usageCode,
        string state, CancellationToken ct = default, Func<bool>? canSend = null,
        bool guardRelease = false)
    {
        var generation = Interlocked.Read(ref _readyGeneration);
        var wireGeneration = Interlocked.Read(ref _wireGeneration);
        if (!IsReady || _stdin is null)
            throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
        if (state is not ("down" or "up" or "canceled" or "double_press") ||
            state == "double_press" && (usagePage != CoreDeviceTouchProtocol.IndigoConsumerUsagePage ||
                usageCode != CoreDeviceTouchProtocol.IndigoHome))
            throw new ArgumentOutOfRangeException(nameof(state));
        await _sendLock.WaitAsync(ct);
        try
        {
            using var inputAdmission = InputAdmission?.Invoke();
            if ((state is "down" or "double_press" || guardRelease) && canSend?.Invoke() == false) return;
            // Recovery may close the gate while this packet waits for the writer.
            if (generation != Interlocked.Read(ref _readyGeneration)) return;
            if (!IsReady || _stdin is null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
            var frame = new
            {
                schema = CoreDeviceTouchProtocol.MessageSchema,
                generation = wireGeneration,
                kind = CoreDeviceTouchProtocol.ButtonMessageKind,
                seq = NextSequence(),
                usagePage = (int)usagePage,
                usageCode = (int)usageCode,
                state,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            await WriteFrameAsync(bytes, ct);
        }
        finally { _sendLock.Release(); }
    }


    public async Task SendPasteTextAsync(string text, CancellationToken ct = default,
        Func<bool>? canSend = null)
    {
        if (SupportsAutomationClipboard)
        {
            await AutomationClipboardAsync("paste_text", text, () => canSend?.Invoke() != false, ct);
            return;
        }
        var generation = Interlocked.Read(ref _readyGeneration);
        var wireGeneration = Interlocked.Read(ref _wireGeneration);
        if (!IsReady || _stdin is null)
            throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
        await _sendLock.WaitAsync(ct);
        try
        {
            using var inputAdmission = InputAdmission?.Invoke();
            if (canSend?.Invoke() == false) return;
            // Recovery may close the gate while this packet waits for the writer.
            if (generation != Interlocked.Read(ref _readyGeneration)) return;
            if (!IsReady || _stdin is null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
            var frame = new
            {
                schema = CoreDeviceTouchProtocol.MessageSchema,
                generation = wireGeneration,
                kind = CoreDeviceTouchProtocol.PasteTextMessageKind,
                seq = NextSequence(),
                text,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            // Validate the encoded payload before writing even the header;
            // an oversized frame terminates the receiver's input loop.
            if (bytes.Length > CoreDeviceTouchProtocol.MaxFrameSize)
                throw new ArgumentException(LocalizationService.Get("ClipboardTextTooLarge"), nameof(text));
            await WriteFrameAsync(bytes, ct);
        }
        finally { _sendLock.Release(); }
    }

    public async Task SendReadClipboardAsync(CancellationToken ct = default, Func<bool>? canSend = null)
    {
        var generation = Interlocked.Read(ref _readyGeneration);
        var wireGeneration = Interlocked.Read(ref _wireGeneration);
        if (!IsReady || _stdin is null)
            throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
        await _sendLock.WaitAsync(ct);
        try
        {
            if (canSend?.Invoke() == false) return;
            // Recovery may close the gate while this packet waits for the writer.
            if (generation != Interlocked.Read(ref _readyGeneration)) return;
            if (!IsReady || _stdin is null)
                throw new InvalidOperationException(LocalizationService.Get("TouchBridgeNotReady"));
            var frame = new
            {
                schema = CoreDeviceTouchProtocol.MessageSchema,
                generation = wireGeneration,
                kind = CoreDeviceTouchProtocol.ReadClipboardMessageKind,
                seq = NextSequence(),
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            await WriteFrameAsync(bytes, ct);
        }
        finally { _sendLock.Release(); }
    }


    private async Task DrainErrorAsync(Process process, StreamReader reader, int bridgeProcessId)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!ReferenceEquals(_process, process)) return;
                _lastStandardError = line;
                _lastDiagnostic = line;
                // Preserve transport failures and tracebacks before later cleanup
                // messages overwrite the last-line startup diagnostic.
                DiagnosticLogger.ReverseControl(_requestedWireless ? "wireless" : "usb",
                    "bridge_stderr", ("bridge_pid", bridgeProcessId), ("message", line));
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    private async Task HandleProcessExitAsync(Process process)
    {
        if (!ReferenceEquals(_process, process)) return;
        int exitCode;
        try { exitCode = process.ExitCode; }
        catch { exitCode = -1; }

        // A launcher crash can leave its child holding stdout and USB. Retire
        // that lifetime before waiting for EOF; otherwise the recovery event
        // itself never reaches the host. Stop owns retirement when requested.
        if (Volatile.Read(ref _stopping) == 0 && _ownedProcess is { } owner &&
            ReferenceEquals(owner.Process, process))
        {
            try { await owner.RetireAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception error)
            {
                DiagnosticLogger.Exception("reverse_control", "bridge_exit_retirement_failed", error);
            }
        }

        // Process.Exited can run before redirected stdout has delivered its
        // final structured error. Let the reader win before adding a fallback.
        var reader = _readerTask;
        if (reader is not null)
        {
            try { await reader.ConfigureAwait(false); }
            catch { }
        }
        if (!ReferenceEquals(_process, process) || Volatile.Read(ref _stopping) != 0 ||
            Interlocked.Exchange(ref _terminalEventReceived, 1) != 0) return;

        IsReady = false;
        var message = LocalizationService.Format("TouchBridgeExitedFormat", exitCode);
        GateOpen = false;
        _lastErrorCode ??= "bridge_exited";
        _readySignal?.TrySetException(CreateStartupException(message));
        OnEvent?.Invoke(new BridgeEvent("error", "bridge_exited", message));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
        _sendLock.Dispose();
    }

    private InvalidOperationException CreateStartupException(string fallback,
        string? reportedMessage = null)
    {
        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(reportedMessage) ? fallback : reportedMessage.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(_lastErrorCode))
            parts.Add(LocalizationService.Format("TouchBridgeErrorCodeFormat", _lastErrorCode));
        if (!string.IsNullOrWhiteSpace(_lastStandardError))
            parts.Add(LocalizationService.Format("TouchBridgeDiagnosticFormat", _lastStandardError.Trim()));
        return new InvalidOperationException(LocalizationService.Join(string.Empty, parts));
    }
}

public static class DateTimeOffsetExtensions
{
    public static long ToUnixTimeNanoseconds(this DateTimeOffset dto)
        => dto.ToUnixTimeMilliseconds() * 1_000_000L;
}
