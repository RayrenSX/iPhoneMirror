using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Services;

internal enum DlssCompatibilityOutcome
{
    None,
    Disabled,
    AlreadyLoaded,
    Loaded,
    RecoveredFromIncompleteInit,
    PackageMissing,
    VerificationFailed,
    StateWriteFailed,
    AccessFailed,
    LoadFailed
}

// User-supplied optional package. Never probe the application directory for proxies.
internal sealed class DlssCompatibility
{
    internal const string ReleasePage = "https://github.com/sdli1995/dlssg_for_sm86/releases/tag/0.4.3-bugfix2";
    private const string DefaultDigest = "032735c063d372d52961ca4583d449fa2f800be74d5d6373da3ee9b574bc0860";
    private const long DefaultArchiveBytes = 145644848;
    internal const string StageLoading = "loading";
    internal const string StageProbing = "probing";
    internal const string StageFirstGeneration = "first_generation";

    private sealed record AttemptRecord(int Schema, string Digest, string AttemptId, string Stage, int Pid, DateTimeOffset StartedUtc);
    private sealed record RecoveryRecord(int Schema, string Digest, string AttemptId, string Stage, DateTimeOffset RecoveredUtc);

    internal sealed class InitializationAttempt : IDisposable
    {
        private readonly DlssCompatibility _owner;
        private readonly string _statePath;
        private readonly string _lockPath;
        private readonly object _attemptGate = new();
        private FileStream? _lockStream;
        private bool _completed;

        internal string AttemptId { get; }
        internal string Stage { get; private set; }

        internal InitializationAttempt(DlssCompatibility owner, string attemptId, string stage,
            string statePath, string lockPath, FileStream lockStream)
        {
            _owner = owner;
            AttemptId = attemptId;
            Stage = stage;
            _statePath = statePath;
            _lockPath = lockPath;
            _lockStream = lockStream;
        }

        internal bool TryAdvanceStage(string nextStage)
        {
            lock (_attemptGate)
            {
                if (_completed) return false;
                try
                {
                    var record = new AttemptRecord(1, _owner._digest, AttemptId, nextStage,
                        Environment.ProcessId, DateTimeOffset.UtcNow);
                    WriteAtomicJson(_statePath, record);
                    Stage = nextStage;
                    DiagnosticLogger.Info("components", "mfg_attempt_stage",
                        ("stage", nextStage), ("attempt_id", AttemptId));
                    return true;
                }
                catch (Exception error)
                {
                    DiagnosticLogger.Warning("components", "mfg_attempt_stage_failed",
                        ("stage", nextStage), ("attempt_id", AttemptId),
                        ("error", error.GetType().Name));
                    return false;
                }
            }
        }

        internal void Complete(string reason = "completed")
        {
            lock (_attemptGate)
            {
                if (_completed) return;
                _completed = true;
                _owner.ReleaseAttempt(this, _statePath, _lockPath, ref _lockStream, reason);
            }
        }

        public void Dispose() => Complete("disposed");
    }

    private static readonly string[] DefaultFiles =
    [
        "THIRD_PARTY_NOTICES.txt",
        "version.dll",
        "dlssg_sm86/backend/sm86_backend.dll",
        "dlssg_sm86/kernels/fg_kernels.dll",
        "dlssg_sm86/runtime/nvngx_dlssg.dll"
    ];

    internal static DlssCompatibility Default { get; } =
        new(Path.Combine(UpdateSettingsStore.UserDataDirectory, "Components", "DlssMfg"));

    // Do not import arbitrary paths or executable overrides from an INI.
    private const string Configuration = """
        [General]
        Enabled=1
        [FrameGeneration]
        Engine=DLSS
        MaxGeneratedFrames=5
        [DLSSG]
        Optimized=1
        Mode=Quality
        Preset=A
        [Runtime]
        Mode=Bundled
        [Logging]
        Level=0
        """;

    private readonly string Root;
    private readonly string Package;
    private readonly string Consent;
    private readonly string RecoveryMarker;
    private readonly string AttemptsDir;
    private readonly string _digest;
    private readonly long _archiveBytes;
    private readonly string[] _files;
    private readonly string _entryDllRelativePath;
    private readonly Func<string, IntPtr> _libraryLoader;
    private readonly bool _useProcessGlobalLoaded;

    // Separate lightweight state lock from heavy I/O / verification / NativeLibrary.Load lock
    // so UI reads, toggle actions and shutdown detach never block on a 145 MiB hash or DLL load.
    private readonly object _stateGate = new();
    private readonly object _loadGate = new();
    private readonly HashSet<string> _ownedAttemptIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> _retainedLockStreams = new();

    private bool _enabledAtStartup;
    private bool _initializationAttempted;
    private bool _recoveredFromIncompleteInit;
    private DlssCompatibilityOutcome _lastOutcome;
    private string? _lastIncompleteStage;
    private IntPtr _instanceProxy;
    private FileStream? _instanceSessionLock;
    private InitializationAttempt? _firstGenerationAttempt;
    private bool _firstGenerationLifecycleAttached;
    private bool _firstGenerationLifecycleClosed;
    private bool _firstGenerationCompleted;

    private static readonly object ProcessGate = new();
    private static IntPtr _proxy;
    private static FileStream? _sessionLock;
    private static NativeCore.NativeDlssLifecycleCallback? _nativeLifecycleDelegate;
    private static DlssCompatibility? _lifecycleOwner;

    internal DlssCompatibility(string root)
        : this(root, null, null, null, null, useProcessGlobalLoaded: true, entryDllRelativePath: null)
    {
    }

    // Internal constructor for isolated regression tests and test doubles.
    internal DlssCompatibility(
        string root,
        string? expectedDigest,
        long? expectedArchiveBytes,
        string[]? expectedFiles,
        Func<string, IntPtr>? libraryLoader,
        bool useProcessGlobalLoaded = true,
        string? entryDllRelativePath = null)
    {
        Root = root;
        _digest = string.IsNullOrWhiteSpace(expectedDigest) ? DefaultDigest : expectedDigest.ToLowerInvariant();
        _archiveBytes = expectedArchiveBytes ?? DefaultArchiveBytes;
        _files = expectedFiles ?? DefaultFiles;
        _entryDllRelativePath = string.IsNullOrWhiteSpace(entryDllRelativePath) ? "version.dll" : entryDllRelativePath;
        _libraryLoader = libraryLoader ?? LoadProductionLibrary;
        _useProcessGlobalLoaded = useProcessGlobalLoaded;

        Package = Path.Combine(root, _digest + ".zip");
        Consent = Path.Combine(root, _digest + ".enabled");
        RecoveryMarker = Path.Combine(root, _digest + ".recovery.json");
        AttemptsDir = Path.Combine(root, "attempts", _digest);

        _enabledAtStartup = Enabled;
        RecoverIfIncomplete();
    }

    private static IntPtr LoadProductionLibrary(string dllPath) =>
        NativeLibrary.Load(dllPath, typeof(DlssCompatibility).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);

    internal bool Installed => File.Exists(Package);
    internal bool Enabled => File.Exists(Consent);
    internal static bool Loaded => Volatile.Read(ref _proxy) != IntPtr.Zero;
    internal bool IsLoaded => _useProcessGlobalLoaded ? Loaded : Volatile.Read(ref _instanceProxy) != IntPtr.Zero;
    internal bool RecoveredFromIncompleteInit
    {
        get { lock (_stateGate) return _recoveredFromIncompleteInit; }
    }
    internal DlssCompatibilityOutcome LastOutcome
    {
        get { lock (_stateGate) return _lastOutcome; }
    }
    internal string? LastIncompleteStage
    {
        get { lock (_stateGate) return _lastIncompleteStage; }
    }

    private static bool IsSharingViolation(IOException error)
    {
        var code = error.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    private static bool IsTransientDeleteError(Exception error) => error switch
    {
        IOException io => (io.HResult & 0xFFFF) is 5 or 32 or 33,
        UnauthorizedAccessException => true,
        _ => false
    };

    private static void EnsureNotReparsePoint(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Compatibility state file cannot be a link.");
    }

    private static void WriteAtomicJson<T>(string path, T payload)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            ComponentCache.EnsureNoLinks(directory);
            Directory.CreateDirectory(directory);
            ComponentCache.EnsureNoLinks(directory);
        }
        EnsureNotReparsePoint(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Distinguishes a missing file (cleaned up concurrently by a healthy peer)
    // from an existing but corrupt state file (which still counts as incomplete).
    private static bool TryReadExistingAttemptRecord(string path, out AttemptRecord? record, out bool missing)
    {
        record = null;
        missing = false;
        try
        {
            var bytes = File.ReadAllBytes(path);
            try { record = JsonSerializer.Deserialize<AttemptRecord>(bytes); }
            catch (JsonException) { record = null; }
            return true;
        }
        catch (FileNotFoundException)
        {
            missing = true;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            missing = true;
            return false;
        }
    }

    private static bool TryReadRecoveryRecord(string path, out RecoveryRecord? record, out bool accessFailed)
    {
        record = null;
        accessFailed = false;
        try
        {
            var bytes = File.ReadAllBytes(path);
            try { record = JsonSerializer.Deserialize<RecoveryRecord>(bytes); }
            catch (JsonException) { record = null; }
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            accessFailed = true;
            return false;
        }
    }

    private static bool TryDeleteFileWithRetry(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return true;
                EnsureNotReparsePoint(path);
                File.Delete(path);
                return !File.Exists(path);
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (Exception error) when (attempt < 4 && IsTransientDeleteError(error))
            {
                Thread.Sleep(50 << attempt);
            }
            catch (IOException)
            {
                return !File.Exists(path);
            }
            catch (UnauthorizedAccessException)
            {
                return !File.Exists(path);
            }
        }
        return !File.Exists(path);
    }

    private enum ScanOutcome { Clean, Recovered, AccessFailed }

    private ScanOutcome ScanAndRecoverIncompleteAttemptsLocked()
    {
        if (!Directory.Exists(Root)) return ScanOutcome.Clean;
        try
        {
            ComponentCache.EnsureNoLinks(Root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticLogger.Warning("components", "mfg_scan_access_failed",
                ("error", error.GetType().Name));
            return ScanOutcome.AccessFailed;
        }

        var orphaned = new List<(string AttemptId, string Stage, DateTimeOffset StartedUtc, string StatePath, string LockPath)>();
        var accessFailed = false;

        if (Directory.Exists(AttemptsDir))
        {
            try
            {
                ComponentCache.EnsureNoLinks(AttemptsDir);
                foreach (var statePath in Directory.EnumerateFiles(AttemptsDir, "*.state"))
                {
                    var fileName = Path.GetFileName(statePath);
                    var attemptId = fileName[..^".state".Length];
                    if (!Guid.TryParseExact(attemptId, "N", out _)) continue;
                    if (_ownedAttemptIds.Contains(attemptId)) continue;

                    var lockPath = Path.Combine(AttemptsDir, attemptId + ".lock");
                    try
                    {
                        if ((File.GetAttributes(statePath) & FileAttributes.ReparsePoint) != 0)
                        {
                            accessFailed = true;
                            continue;
                        }
                        if (File.Exists(lockPath))
                        {
                            if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                            {
                                accessFailed = true;
                                continue;
                            }
                            using var probeLock = new FileStream(lockPath, FileMode.Open,
                                FileAccess.ReadWrite, FileShare.None);
                            // Re-check statePath AFTER acquiring probeLock: a live peer that
                            // cleanly finished deletes statePath before releasing lockPath.
                            if (!TryReadExistingAttemptRecord(statePath, out var record, out var missing))
                            {
                                if (missing) continue;
                            }
                            var stage = string.IsNullOrWhiteSpace(record?.Stage) ? "unknown" : record.Stage;
                            var started = record?.StartedUtc ?? DateTimeOffset.MinValue;
                            orphaned.Add((attemptId, stage, started, statePath, lockPath));
                        }
                        else
                        {
                            // No lock file: verify statePath still exists right now before
                            // counting it as orphaned (a peer could have deleted both files).
                            if (!TryReadExistingAttemptRecord(statePath, out var record, out var missing))
                            {
                                if (missing) continue;
                            }
                            var stage = string.IsNullOrWhiteSpace(record?.Stage) ? "unknown" : record.Stage;
                            var started = record?.StartedUtc ?? DateTimeOffset.MinValue;
                            orphaned.Add((attemptId, stage, started, statePath, lockPath));
                        }
                    }
                    catch (IOException error) when (IsSharingViolation(error))
                    {
                        // Lock busy: another live instance still owns this initialization attempt.
                    }
                    catch (FileNotFoundException)
                    {
                        // Cleaned up concurrently by its owner or another recovering instance.
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        accessFailed = true;
                        DiagnosticLogger.Warning("components", "mfg_attempt_probe_access_failed",
                            ("attempt_id", attemptId), ("error", error.GetType().Name),
                            ("hresult", $"0x{error.HResult:X8}"));
                    }
                }

                // Reclaim stale orphan lock and interrupted atomic .tmp files.
                foreach (var lockPath in Directory.EnumerateFiles(AttemptsDir, "*.lock"))
                {
                    var attemptId = Path.GetFileName(lockPath)[..^".lock".Length];
                    if (!Guid.TryParseExact(attemptId, "N", out _) || _ownedAttemptIds.Contains(attemptId)) continue;
                    var statePath = Path.Combine(AttemptsDir, attemptId + ".state");
                    if (File.Exists(statePath)) continue;
                    try
                    {
                        if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0) continue;
                        using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                        File.Delete(lockPath);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                var staleCutoff = DateTime.UtcNow.AddSeconds(-30);
                foreach (var tmpPath in Directory.EnumerateFiles(AttemptsDir, "*.tmp"))
                {
                    try
                    {
                        if ((File.GetAttributes(tmpPath) & FileAttributes.ReparsePoint) != 0) continue;
                        // Only reclaim genuinely stale temp files so a concurrent writer's
                        // brief Close -> File.Move window is never raced.
                        if (File.GetLastWriteTimeUtc(tmpPath) > staleCutoff) continue;
                        using (new FileStream(tmpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                        File.Delete(tmpPath);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                accessFailed = true;
                DiagnosticLogger.Warning("components", "mfg_attempts_dir_access_failed",
                    ("error", error.GetType().Name), ("hresult", $"0x{error.HResult:X8}"));
            }
        }

        if (orphaned.Count > 0)
        {
            orphaned.Sort((a, b) => a.StartedUtc.CompareTo(b.StartedUtc));
            var latest = orphaned[^1];
            _enabledAtStartup = false;
            _recoveredFromIncompleteInit = true;
            _lastIncompleteStage = latest.Stage;
            _lastOutcome = DlssCompatibilityOutcome.RecoveredFromIncompleteInit;

            // Persist the recovery latch before consuming the only crash evidence.
            // If it cannot be persisted, retain the orphan so a later startup also fails closed.
            var recoveryPersisted = false;
            try
            {
                var recovery = new RecoveryRecord(1, _digest, latest.AttemptId, latest.Stage, DateTimeOffset.UtcNow);
                WriteAtomicJson(RecoveryMarker, recovery);
                recoveryPersisted = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagnosticLogger.Warning("components", "mfg_recovery_marker_write_failed",
                    ("error", error.GetType().Name), ("hresult", $"0x{error.HResult:X8}"));
            }

            try
            {
                EnsureNotReparsePoint(Consent);
                if (File.Exists(Consent)) File.Delete(Consent);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagnosticLogger.Warning("components", "mfg_revoke_consent_failed",
                    ("error", error.GetType().Name), ("hresult", $"0x{error.HResult:X8}"));
            }

            if (recoveryPersisted)
            {
                foreach (var orphan in orphaned)
                    if (TryDeleteFileWithRetry(orphan.StatePath))
                        TryDeleteFileWithRetry(orphan.LockPath);
            }

            DiagnosticLogger.Warning("components", "mfg_recovered_incomplete",
                ("stage", latest.Stage), ("attempt_id", latest.AttemptId), ("loaded", IsLoaded));
            return ScanOutcome.Recovered;
        }

        if (File.Exists(RecoveryMarker))
        {
            try { EnsureNotReparsePoint(RecoveryMarker); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ScanOutcome.AccessFailed;
            }
            if (!TryReadRecoveryRecord(RecoveryMarker, out var recovery, out var recoveryAccessFailed))
            {
                if (recoveryAccessFailed) return ScanOutcome.AccessFailed;
                return accessFailed ? ScanOutcome.AccessFailed : ScanOutcome.Clean;
            }
            if (!Enabled)
            {
                _enabledAtStartup = false;
                _recoveredFromIncompleteInit = true;
                _lastIncompleteStage = recovery?.Stage ?? "unknown";
                if (_lastOutcome == DlssCompatibilityOutcome.None)
                    _lastOutcome = DlssCompatibilityOutcome.RecoveredFromIncompleteInit;
            }
            else
            {
                // A new explicit enable removes RecoveryMarker. Coexistence is always a
                // pending recovery, even if wall-clock time or file timestamps have changed.
                _enabledAtStartup = false;
                _recoveredFromIncompleteInit = true;
                _lastIncompleteStage = recovery?.Stage ?? "unknown";
                _lastOutcome = DlssCompatibilityOutcome.RecoveredFromIncompleteInit;
                try
                {
                    EnsureNotReparsePoint(Consent);
                    File.Delete(Consent);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return ScanOutcome.Recovered;
            }
        }

        return accessFailed ? ScanOutcome.AccessFailed : ScanOutcome.Clean;
    }

    internal bool RecoverIfIncomplete()
    {
        lock (_stateGate)
        {
            return ScanAndRecoverIncompleteAttemptsLocked() == ScanOutcome.Recovered || _recoveredFromIncompleteInit;
        }
    }

    private void CleanOldSessions()
    {
        if (!Directory.Exists(Root)) return;
        try { ComponentCache.EnsureNoLinks(Root); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }

        foreach (var directory in Directory.EnumerateDirectories(Root, "run-*"))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory)[4..], "N", out _)) continue;
            try
            {
                ComponentCache.EnsureNoLinks(directory);
                using (new FileStream(Path.Combine(directory, ".session"), FileMode.Open,
                    FileAccess.ReadWrite, FileShare.None)) { }
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { } // Another instance may still own this session.
            catch (UnauthorizedAccessException) { }
        }
    }

    internal void SetEnabled(bool enabled)
    {
        lock (_stateGate)
        {
            ComponentCache.EnsureNoLinks(Root);
            if (!enabled)
            {
                if (Directory.Exists(Root))
                {
                    EnsureNotReparsePoint(Consent);
                    if (File.Exists(Consent)) File.Delete(Consent);
                    EnsureNotReparsePoint(RecoveryMarker);
                    if (File.Exists(RecoveryMarker)) File.Delete(RecoveryMarker);
                }
                _enabledAtStartup = false;
                _recoveredFromIncompleteInit = false;
                _lastIncompleteStage = null;
                if (!IsLoaded) _lastOutcome = DlssCompatibilityOutcome.Disabled;
                return;
            }
            if (!Installed) throw new FileNotFoundException("Compatibility archive not found.", Package);
            EnsureNotReparsePoint(RecoveryMarker);
            if (File.Exists(RecoveryMarker)) File.Delete(RecoveryMarker);
            EnsureNotReparsePoint(Consent);
            if (!File.Exists(Consent))
            {
                using var marker = new FileStream(Consent, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.Flush(flushToDisk: true);
            }
            _recoveredFromIncompleteInit = false;
            _lastIncompleteStage = null;
            if (!IsLoaded) _lastOutcome = DlssCompatibilityOutcome.None;
        }
    }

    private void Verify(Stream input)
    {
        if (input.Length != _archiveBytes ||
            !_digest.Equals(Convert.ToHexString(SHA256.HashData(input)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected DLSS compatibility archive.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var name in _files)
            if (zip.GetEntry(name) is not { Length: > 0 and <= 268435456 })
                throw new InvalidDataException("Missing compatibility component.");
    }

    internal async Task ImportAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != _archiveBytes) throw new InvalidDataException();
        await using var cacheLock = await ComponentCache.AcquireCacheLockAsync(Root, token);
        var temporary = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                await input.CopyToAsync(output, token);
                output.Position = 0;
                Verify(output);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            EnsureNotReparsePoint(Package);
            File.Move(temporary, Package, overwrite: true);
            lock (_stateGate)
            {
                if (File.Exists(RecoveryMarker))
                {
                    try
                    {
                        EnsureNotReparsePoint(RecoveryMarker);
                        File.Delete(RecoveryMarker);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                _recoveredFromIncompleteInit = false;
                _lastIncompleteStage = null;
                if (!IsLoaded) _lastOutcome = DlssCompatibilityOutcome.None;
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private InitializationAttempt CreatePersistedAttemptLocked(string stage)
    {
        ComponentCache.EnsureNoLinks(Root);
        Directory.CreateDirectory(AttemptsDir);
        ComponentCache.EnsureNoLinks(AttemptsDir);

        var attemptId = Guid.NewGuid().ToString("N");
        var lockPath = Path.Combine(AttemptsDir, attemptId + ".lock");
        var statePath = Path.Combine(AttemptsDir, attemptId + ".state");
        FileStream? lockStream = null;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            lockStream.Flush(flushToDisk: true);
            var record = new AttemptRecord(1, _digest, attemptId, stage,
                Environment.ProcessId, DateTimeOffset.UtcNow);
            WriteAtomicJson(statePath, record);
            if (!File.Exists(statePath))
                throw new IOException("Initialization state marker was not persisted.");
            _ownedAttemptIds.Add(attemptId);
            DiagnosticLogger.Info("components", "mfg_attempt_stage",
                ("stage", stage), ("attempt_id", attemptId));
            return new InitializationAttempt(this, attemptId, stage, statePath, lockPath, lockStream);
        }
        catch
        {
            TryDeleteFileWithRetry(statePath);
            try { lockStream?.Dispose(); } catch { }
            TryDeleteFileWithRetry(lockPath);
            throw;
        }
    }

    private void ReleaseAttempt(InitializationAttempt attempt, string statePath, string lockPath,
        ref FileStream? lockStream, string reason)
    {
        // Delete statePath BEFORE releasing lockStream so no concurrent peer can
        // acquire lockPath while statePath still exists and misclassify as a crash.
        var stateRemoved = TryDeleteFileWithRetry(statePath);
        if (stateRemoved)
        {
            try { lockStream?.Dispose(); }
            catch (IOException) { }
            lockStream = null;

            TryDeleteFileWithRetry(lockPath);
            lock (_stateGate)
            {
                _ownedAttemptIds.Remove(attempt.AttemptId);
            }
        }
        else
        {
            // Keep lockStream strongly referenced and held until process exit rather than
            // letting GC finalization release the lock while an undeleted .state file remains.
            lock (_stateGate)
            {
                if (lockStream is not null)
                {
                    _retainedLockStreams.Add(lockStream);
                    lockStream = null;
                }
            }
            DiagnosticLogger.Warning("components", "mfg_attempt_state_delete_failed",
                ("attempt_id", attempt.AttemptId), ("reason", reason));
        }

        DiagnosticLogger.Info("components", "mfg_attempt_stage",
            ("stage", reason), ("attempt_id", attempt.AttemptId));
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                ComponentCache.EnsureNoLinks(path);
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void FinishStartupAttempt(DlssCompatibilityOutcome outcome)
    {
        lock (_stateGate)
        {
            _initializationAttempted = true;
            _lastOutcome = outcome;
        }
    }

    // Load the proxy once, but guard every retry up to the first NGX probe.
    // Returns an active attempt handle that must be completed after the first
    // capability probe finishes (or returns null when loading was skipped/blocked).
    internal InitializationAttempt? BeginStartupLoad()
    {
        lock (_loadGate)
        {
            ScanOutcome scan;
            bool enabledSnapshot;
            bool recovered;
            lock (_stateGate)
            {
                if (IsLoaded)
                {
                    // Cancellation can occur after Load returns but before runtime
                    // registration. The previous attempt has already been closed.
                    _initializationAttempted = true;
                    _lastOutcome = DlssCompatibilityOutcome.AlreadyLoaded;
                    return CreatePersistedAttemptLocked(StageProbing);
                }
                if (_initializationAttempted) return null;
                if (!Directory.Exists(Root))
                {
                    _initializationAttempted = true;
                    _lastOutcome = DlssCompatibilityOutcome.Disabled;
                    return null;
                }
                scan = ScanAndRecoverIncompleteAttemptsLocked();
                if (scan == ScanOutcome.Recovered)
                {
                    _initializationAttempted = true;
                    return null;
                }
                enabledSnapshot = _enabledAtStartup;
                recovered = _recoveredFromIncompleteInit;
            }

            CleanOldSessions();

            if (scan == ScanOutcome.AccessFailed)
            {
                FinishStartupAttempt(DlssCompatibilityOutcome.AccessFailed);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "access_failed"));
                throw new UnauthorizedAccessException("Cannot access DLSS compatibility initialization state.");
            }

            if (!enabledSnapshot || !Enabled)
            {
                lock (_stateGate)
                {
                    _initializationAttempted = true;
                    if (!recovered) _lastOutcome = DlssCompatibilityOutcome.Disabled;
                }
                return null;
            }

            try
            {
                ComponentCache.EnsureNoLinks(Root);
                EnsureNotReparsePoint(Consent);
            }
            catch (Exception)
            {
                FinishStartupAttempt(DlssCompatibilityOutcome.AccessFailed);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "access_failed"));
                throw;
            }

            if (!File.Exists(Package))
            {
                FinishStartupAttempt(DlssCompatibilityOutcome.PackageMissing);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "package_missing"));
                throw new FileNotFoundException("Compatibility archive not found.", Package);
            }

            if ((File.GetAttributes(Package) & FileAttributes.ReparsePoint) != 0)
            {
                FinishStartupAttempt(DlssCompatibilityOutcome.VerificationFailed);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "reparse_point"));
                throw new InvalidDataException("Compatibility archive cannot be a link.");
            }

            string? session = null;
            FileStream? sessionLock = null;
            try
            {
                using var input = new FileStream(Package, FileMode.Open, FileAccess.Read, FileShare.Read);
                Verify(input);
                input.Position = 0;
                using var zip = new ZipArchive(input, ZipArchiveMode.Read);
                // Extract only known entries into a fresh directory. Cached DLLs,
                // modified settings and JIT output must never be reused as inputs.
                session = Path.Combine(Root, "run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(session);
                sessionLock = new FileStream(Path.Combine(session, ".session"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None);
                foreach (var name in _files)
                {
                    var target = Path.Combine(session, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    zip.GetEntry(name)!.ExtractToFile(target);
                }
                File.WriteAllText(Path.Combine(session, "dlssg_sm86.ini"), Configuration);
            }
            catch (FileNotFoundException)
            {
                sessionLock?.Dispose();
                if (session is not null) TryDeleteDirectory(session);
                FinishStartupAttempt(DlssCompatibilityOutcome.PackageMissing);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "package_missing"));
                throw;
            }
            catch (InvalidDataException)
            {
                sessionLock?.Dispose();
                if (session is not null) TryDeleteDirectory(session);
                FinishStartupAttempt(DlssCompatibilityOutcome.VerificationFailed);
                DiagnosticLogger.Warning("components", "mfg_load_skipped", ("reason", "verification_failed"));
                throw;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                sessionLock?.Dispose();
                if (session is not null) TryDeleteDirectory(session);
                var outcome = session is null
                    ? DlssCompatibilityOutcome.AccessFailed
                    : DlssCompatibilityOutcome.StateWriteFailed;
                FinishStartupAttempt(outcome);
                DiagnosticLogger.Warning("components", "mfg_load_skipped",
                    ("reason", session is null ? "package_read_failed" : "extract_write_failed"));
                throw;
            }

            InitializationAttempt attempt;
            try
            {
                lock (_stateGate)
                {
                    attempt = CreatePersistedAttemptLocked(StageLoading);
                }
            }
            catch (Exception error)
            {
                sessionLock.Dispose();
                TryDeleteDirectory(session);
                FinishStartupAttempt(DlssCompatibilityOutcome.StateWriteFailed);
                DiagnosticLogger.Warning("components", "mfg_load_skipped",
                    ("reason", "state_write_failed"), ("error", error.GetType().Name));
                throw;
            }

            var entryDll = Path.Combine(session, _entryDllRelativePath);
            IntPtr loadedHandle;
            bool alreadyLoaded = false;
            try
            {
                if (_useProcessGlobalLoaded)
                {
                    lock (ProcessGate)
                    {
                        if (Volatile.Read(ref _proxy) != IntPtr.Zero)
                        {
                            alreadyLoaded = true;
                        }
                        else
                        {
                            loadedHandle = _libraryLoader(entryDll);
                            if (loadedHandle == IntPtr.Zero)
                                throw new DllNotFoundException("Compatibility loader returned a null handle.");
                            Volatile.Write(ref _proxy, loadedHandle);
                            _sessionLock?.Dispose();
                            _sessionLock = sessionLock;
                        }
                    }
                }
                else
                {
                    loadedHandle = _libraryLoader(entryDll);
                    if (loadedHandle == IntPtr.Zero)
                        throw new DllNotFoundException("Compatibility loader returned a null handle.");
                    Volatile.Write(ref _instanceProxy, loadedHandle);
                    _instanceSessionLock?.Dispose();
                    _instanceSessionLock = sessionLock;
                }
            }
            catch (Exception)
            {
                attempt.Complete("load_exception");
                sessionLock.Dispose();
                TryDeleteDirectory(session);
                FinishStartupAttempt(DlssCompatibilityOutcome.LoadFailed);
                throw;
            }

            if (alreadyLoaded)
            {
                sessionLock.Dispose();
                TryDeleteDirectory(session);
                FinishStartupAttempt(DlssCompatibilityOutcome.AlreadyLoaded);
                attempt.TryAdvanceStage(StageProbing);
                return attempt;
            }

            FinishStartupAttempt(DlssCompatibilityOutcome.Loaded);
            attempt.TryAdvanceStage(StageProbing);
            return attempt;
        }
    }

    // Legacy entry point used by direct tests: completes the load-only phase cleanly.
    internal void LoadIfEnabled()
    {
        using var attempt = BeginStartupLoad();
    }

    internal bool AttachFirstGenerationLifecycle()
    {
        if (!IsLoaded) return true;
        NativeCore.NativeDlssLifecycleCallback? callbackToRegister = null;
        lock (_stateGate)
        {
            if (_firstGenerationLifecycleClosed) return false;
            if (_firstGenerationLifecycleAttached || _firstGenerationCompleted) return true;
            _firstGenerationLifecycleAttached = true;
            if (_useProcessGlobalLoaded)
            {
                lock (ProcessGate)
                {
                    _lifecycleOwner = this;
                    _nativeLifecycleDelegate ??= OnNativeDlssLifecycleEvent;
                    callbackToRegister = _nativeLifecycleDelegate;
                }
            }
        }
        if (callbackToRegister is not null)
        {
            try
            {
                NativeCore.im_set_dlss_lifecycle_callback(callbackToRegister);
            }
            catch (Exception error)
            {
                lock (_stateGate)
                {
                    _firstGenerationLifecycleAttached = false;
                    if (_useProcessGlobalLoaded)
                    {
                        lock (ProcessGate)
                        {
                            if (ReferenceEquals(_lifecycleOwner, this))
                                _lifecycleOwner = null;
                        }
                    }
                }
                DiagnosticLogger.Warning("components", "mfg_lifecycle_attach_failed",
                    ("error", error.GetType().Name));
                return false;
            }
        }
        return true;
    }

    internal async Task DisposeCoreAndDetachFirstGenerationAsync(Func<Task> disposeCore)
    {
        var coreStopped = false;
        try
        {
            await disposeCore();
            coreStopped = true;
        }
        finally
        {
            DetachFirstGenerationLifecycle(coreStopped);
        }
    }

    internal void DetachFirstGenerationLifecycle(bool coreStopped = true)
    {
        bool shouldClearNative = false;
        InitializationAttempt? pending = null;
        lock (_stateGate)
        {
            var wasAttached = _firstGenerationLifecycleAttached;
            _firstGenerationLifecycleAttached = false;
            _firstGenerationLifecycleClosed = true;
            if (_useProcessGlobalLoaded)
            {
                lock (ProcessGate)
                {
                    if (ReferenceEquals(_lifecycleOwner, this))
                    {
                        _lifecycleOwner = null;
                        shouldClearNative = true;
                    }
                }
            }
            // On failed native shutdown, keep the marker and its lock alive until
            // process exit. A repeated detach must not consume that crash evidence.
            if (coreStopped && wasAttached)
            {
                pending = _firstGenerationAttempt;
                _firstGenerationAttempt = null;
            }
        }
        // Call into native without holding any managed lock so any in-flight native
        // callback can finish cleanly without lock-order inversion.
        if (shouldClearNative)
        {
            try { NativeCore.im_set_dlss_lifecycle_callback(null); }
            catch (Exception) { }
        }
        pending?.Complete("shutdown");
    }

    private static int OnNativeDlssLifecycleEvent(uint lifecycleEvent)
    {
        DlssCompatibility? owner;
        lock (ProcessGate) owner = _lifecycleOwner;
        return owner?.HandleFirstGenerationEvent(lifecycleEvent) ?? 0;
    }

    internal int HandleFirstGenerationEvent(uint lifecycleEvent)
    {
        lock (_stateGate)
        {
            // A native callback may have captured the owner before detachment.
            // Serialize all event completion with detachment so no late event
            // can remove a marker preserved for recovery after a failed shutdown.
            if (!_firstGenerationLifecycleAttached || !IsLoaded) return 0;
            switch (lifecycleEvent)
            {
                case 1: // Begin
                    if (_firstGenerationCompleted || _firstGenerationAttempt is not null) return 1;
                    try
                    {
                        _firstGenerationAttempt = CreatePersistedAttemptLocked(StageFirstGeneration);
                    }
                    catch (Exception error)
                    {
                        DiagnosticLogger.Warning("components", "mfg_first_gen_marker_failed",
                            ("error", error.GetType().Name));
                        return 0;
                    }
                    break;
                case 2: // First output ready
                case 3: // Aborted before first output (error or orderly stop)
                    if (lifecycleEvent == 2) _firstGenerationCompleted = true;
                    var pending = _firstGenerationAttempt;
                    _firstGenerationAttempt = null;
                    pending?.Complete(lifecycleEvent == 2 ? "first_output_ready" : "first_gen_aborted");
                    break;
            }
            return 1;
        }
    }
}
