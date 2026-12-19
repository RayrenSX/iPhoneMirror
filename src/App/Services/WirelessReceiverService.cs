using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using IPhoneMirror.App.Localization;

namespace IPhoneMirror.App.Services;

internal enum WirelessReceiverBackend
{
    Original,
    UxPlay,
}

internal sealed class WirelessReceiverBackendOption(
    WirelessReceiverBackend backend, string resourceKey) : INotifyPropertyChanged
{
    internal WirelessReceiverBackend Backend { get; } = backend;
    public string Label => LocalizationService.Get(resourceKey);
    public string CompactLabel => Backend == WirelessReceiverBackend.UxPlay ? "UxPlay" : Label;
    public override string ToString() => Label;
    internal void NotifyLanguageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CompactLabel)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class WirelessReceiverRuntime(
    WirelessReceiverBackend backend, string executableName, string overrideEnvironmentVariable,
    string relativeDirectory, IReadOnlyList<string> requiredRuntimeFiles,
    bool requiresBundleIntegrity)
{
    internal WirelessReceiverBackend Backend { get; } = backend;
    internal string ExecutableName { get; } = executableName;
    internal string OverrideEnvironmentVariable { get; } = overrideEnvironmentVariable;
    internal string RelativeDirectory { get; } = relativeDirectory;
    internal IReadOnlyList<string> RequiredRuntimeFiles { get; } = requiredRuntimeFiles;
    internal bool RequiresBundleIntegrity { get; } = requiresBundleIntegrity;
}

internal sealed class WirelessDisplayProfile(
    string id, string resourceKey, uint width, uint height, uint frameRate,
    AppleDisplaySpecification? nativeDisplay = null) :
    INotifyPropertyChanged
{
    internal string Id { get; } = id;
    internal uint Width { get; } = width;
    internal uint Height { get; } = height;
    internal uint FrameRate { get; } = frameRate;
    internal AppleDisplaySpecification? NativeDisplay { get; } = nativeDisplay;
    public string ResolutionLabel => NativeDisplay is { } display
        ? LocalizationService.Format(resourceKey, display.Family, display.Width, display.Height)
        : LocalizationService.Get(resourceKey);
    public string Label => $"{ResolutionLabel} · {FrameRate} fps";
    public override string ToString() => Label;

    // Legacy settings only stored the resolution ID. Keep its old preset rate
    // until a user explicitly selects a different rate.
    internal WirelessDisplayProfile WithFrameRate(int? rate) =>
        rate is int fps && fps != FrameRate && WirelessReceiverConfiguration.FrameRates.Contains(fps)
            ? new(Id, resourceKey, Width, Height, (uint)fps, NativeDisplay)
            : this;

    internal bool Matches(WirelessDisplayProfile other) => Id == other.Id && FrameRate == other.FrameRate;
    internal void NotifyLanguageChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResolutionLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal static class WirelessReceiverConfiguration
{
    internal const int DefaultRaopPort = 5001;
    internal static bool IsValidRaopPort(int port) => port is >= 1 and <= 65535 && port is not (5011 or 7001 or 7011 or 7100 or 8090);
    internal static int NormalizeRaopPort(int port) => IsValidRaopPort(port) ? port : DefaultRaopPort;

    internal static string? CheckRaopPortAvailability(int port)
    {
        if (!IsValidRaopPort(port)) return LocalizationService.Get("WirelessRaopPortInvalid");
        // An exclusive bind catches occupied/reserved ports without taking
        // over another application's listener. The receiver binds after this
        // probe, so the host remains the authority if another process races it.
        try
        {
            using var ipv4 = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { ExclusiveAddressUse = true };
            ipv4.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port));
            if (System.Net.Sockets.Socket.OSSupportsIPv6)
            {
                using var ipv6 = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetworkV6,
                    System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { ExclusiveAddressUse = true, DualMode = false };
                ipv6.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Any, port));
            }
            return null;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return LocalizationService.Format("WirelessRaopPortUnavailableFormat", port);
        }
    }

    internal const string DefaultReceiverName = "Mirract AirPlay";
    internal const string MediaReceiverName = "Mirract Video";
    internal const string ExecutableName = "iPhoneMirror.WirelessHost.exe";
    internal const string UxPlayExecutableName = "iPhoneMirror.UxPlayHost.exe";
    private static readonly string[] OriginalRequiredRuntimeFiles =
    [
        "airplay2dll.dll",
        "avcodec-58.dll",
        "avutil-56.dll",
        "dnssd.dll",
        "swresample-3.dll",
        "swscale-5.dll",
    ];
    private static readonly string[] UxPlayRequiredRuntimeFiles =
    [
        "uxplay.exe",
        "LICENSE",
        "SOURCE.md",
        "bin\\libgstreamer-1.0-0.dll",
        "bin\\libgstbase-1.0-0.dll",
        "bin\\libgstvideo-1.0-0.dll",
        "bin\\libgstaudio-1.0-0.dll",
        "bin\\libgstapp-1.0-0.dll",
        "bin\\libgstpbutils-1.0-0.dll",
        "bin\\libgsttag-1.0-0.dll",
        "bin\\libglib-2.0-0.dll",
        "bin\\libgobject-2.0-0.dll",
        "bin\\libplist-2.0.dll",
        "bin\\libgcc_s_seh-1.dll",
        "bin\\dnssd.dll",
        "lib\\gstreamer-1.0\\libgstapp.dll",
        "lib\\gstreamer-1.0\\libgstcoreelements.dll",
        "lib\\gstreamer-1.0\\libgstplayback.dll",
        "lib\\gstreamer-1.0\\libgstautodetect.dll",
        "lib\\gstreamer-1.0\\libgstaudioconvert.dll",
        "lib\\gstreamer-1.0\\libgstaudioresample.dll",
        "lib\\gstreamer-1.0\\libgstlevel.dll",
        "lib\\gstreamer-1.0\\libgstvolume.dll",
        "lib\\gstreamer-1.0\\libgstvideoconvertscale.dll",
        "lib\\gstreamer-1.0\\libgsty4m.dll",
        "lib\\gstreamer-1.0\\libgstvideoparsersbad.dll",
        "lib\\gstreamer-1.0\\libgstlibav.dll",
    ];
    private static readonly WirelessReceiverRuntime OriginalRuntime = new(
        WirelessReceiverBackend.Original, ExecutableName, "IPHONE_MIRROR_AIRPLAY_HOST",
        "Wireless", OriginalRequiredRuntimeFiles, requiresBundleIntegrity: true);
    private static readonly WirelessReceiverRuntime UxPlayRuntime = new(
        WirelessReceiverBackend.UxPlay, UxPlayExecutableName, "IPHONE_MIRROR_UXPLAY_HOST",
        Path.Combine("Wireless", "UxPlay"), UxPlayRequiredRuntimeFiles,
        requiresBundleIntegrity: false);
    internal static IReadOnlyList<WirelessReceiverBackendOption> BackendOptions { get; } =
    [
        new(WirelessReceiverBackend.Original, "WirelessBackendOriginal"),
        new(WirelessReceiverBackend.UxPlay, "WirelessBackendUxPlay"),
    ];
    internal static IReadOnlyList<int> FrameRates { get; } = [60, 30];
    // Keep legacy/model-specific capabilities internal. Every settings surface
    // binds to the same four choices, with one automatic original-quality mode.
    internal static IReadOnlyList<WirelessDisplayProfile> DisplayProfiles { get; } =
    [
        new("maximum", "WirelessProfileMaximum", 2880, 2880, 60),
        new("1080p", "WirelessProfile1080p", 1920, 1080, 60),
        new("720p", "WirelessProfile720p", 1280, 720, 30),
        new("540p", "WirelessProfile540p", 960, 540, 30),
    ];
    // Diagnostic capability only: it is never a settings choice or saved ID.
    internal const string DiagnosticOriginalCapabilityEnvironment =
        "IPHONE_MIRROR_DIAGNOSTIC_ORIGINAL_CAPABILITY";
    internal static WirelessDisplayProfile ExperimentalOriginalWideProfile { get; } =
        new("diagnostic-original-wide", "WirelessProfileMaximum", 5120, 2880, 60);
    internal static IReadOnlyList<WirelessDisplayProfile> SupportedProfiles { get; } = CreateDisplayProfiles();

    private static IReadOnlyList<WirelessDisplayProfile> CreateDisplayProfiles()
    {
        var profiles = DisplayProfiles.ToList();
        // Preserve saved IDs and the verified iPhone envelope.
        profiles.Add(new("maximum-ipad", "WirelessProfileMaximumIpad", 2360, 2360, 60));
        profiles.Add(new("maximum-ipad-pro", "WirelessProfileMaximumIpadPro", 2732, 2732, 60));
        // Retain saved profile IDs and their ordering. Add every remaining
        // physical display group as a long-edge square, so selecting native
        // pixels never makes a receiver capability depend on orientation.
        foreach (var display in AppleDisplayCatalog.Products
            .GroupBy(product => product.LongEdge).OrderBy(group => group.Key)
            .Select(group => group.First()))
        {
            if (profiles.Any(profile => profile.Width == display.LongEdge && profile.Height == display.LongEdge))
                continue;
            profiles.Add(new($"native-{display.LongEdge}", "WirelessProfileNativeDimensions",
                display.LongEdge, display.LongEdge, 60, display));
        }
        return profiles.AsReadOnly();
    }

    internal static WirelessDisplayProfile? NativeProfileFor(string productType) =>
        AppleDisplayCatalog.Find(productType) is { } display
            ? SupportedProfiles.First(profile => profile.Width == display.LongEdge && profile.Height == display.LongEdge)
            : null;
    internal static WirelessDisplayProfile DefaultDisplayProfile => DisplayProfiles[1];

    internal static WirelessDisplayProfile ProfileForSavedId(string? id)
    {
        var saved = SupportedProfiles.FirstOrDefault(profile =>
            string.Equals(profile.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        return saved is null ? DefaultDisplayProfile :
            RequiresOriginalQualityWarning(saved) ? DisplayProfiles[0] :
            DisplayProfiles.First(profile => profile.Id == saved.Id);
    }

    internal static WirelessDisplayProfile ResolveDisplayProfile(
        WirelessDisplayProfile selected, IEnumerable<string> productTypes)
    {
        if (!RequiresOriginalQualityWarning(selected)) return selected;
        var models = productTypes.Distinct(StringComparer.Ordinal).ToArray();
        var native = models.Select(NativeProfileFor).ToArray();
        // Before discovery (or for an unknown model), let the sender negotiate
        // within the full envelope. Never guess a smaller panel size.
        if (native.Length == 0 || native.Any(profile => profile is null))
            return DisplayProfiles[0].WithFrameRate((int)selected.FrameRate);
        // One receiver serves multiple phones. Both axes must accommodate the
        // largest phone in either orientation; frames keep their actual size.
        return native.OrderByDescending(profile => profile!.Width).First()!.WithFrameRate((int)selected.FrameRate);
    }

    internal static WirelessDisplayProfile ReceiverCapabilityFor(WirelessDisplayProfile profile) =>
        ReceiverCapabilityFor(profile,
            Environment.GetEnvironmentVariable(DiagnosticOriginalCapabilityEnvironment));

    internal static WirelessDisplayProfile ReceiverCapabilityFor(
        WirelessDisplayProfile profile, string? diagnosticCapability)
    {
        // Scaled quality choices keep their exact advertised capability even
        // when a diagnostic launch environment is inherited.
        if (!RequiresOriginalQualityWarning(profile)) return profile;
        var configured = diagnosticCapability?.Trim();
        if (string.IsNullOrEmpty(configured) || configured == "square")
            return DisplayProfiles[0].WithFrameRate((int)profile.FrameRate);
        if (configured == "wide") return ExperimentalOriginalWideProfile.WithFrameRate((int)profile.FrameRate);
        // The listener starts before sender discovery. A native experiment
        // must therefore name the exact catalog ProductType explicitly; it
        // must not guess from the first device on a shared receiver.
        const string nativePrefix = "native:";
        if (configured.StartsWith(nativePrefix, StringComparison.Ordinal) &&
            NativeProfileFor(configured[nativePrefix.Length..]) is { } native)
            return native.WithFrameRate((int)profile.FrameRate);
        // Never interpret arbitrary dimensions or log the untrusted value.
        DiagnosticLogger.Warning("wireless", "original_capability_override_rejected");
        return DisplayProfiles[0].WithFrameRate((int)profile.FrameRate);
    }

    internal static WirelessReceiverBackend NormalizeBackend(
        WirelessReceiverBackend backend) => Enum.IsDefined(backend)
        ? backend
        : WirelessReceiverBackend.Original;

    internal static WirelessReceiverRuntime GetRuntime(WirelessReceiverBackend backend) =>
        NormalizeBackend(backend) == WirelessReceiverBackend.UxPlay
            ? UxPlayRuntime
            : OriginalRuntime;

    internal static WirelessReceiverBackendOption GetBackendOption(
        WirelessReceiverBackend backend)
    {
        var normalized = NormalizeBackend(backend);
        return BackendOptions.First(option => option.Backend == normalized);
    }

    internal static bool SupportsMediaCast(WirelessReceiverBackend backend) =>
        true; // The dedicated video receiver is independent of the mirror backend.

    internal static bool RequiresOriginalQualityWarning(WirelessDisplayProfile profile) =>
        profile.Id is "maximum" or "maximum-ipad" or "maximum-ipad-pro" || profile.NativeDisplay is not null;

    internal static bool IsSupportedDisplayProfile(uint width, uint height, uint frameRate) =>
        FrameRates.Contains((int)frameRate) && SupportedProfiles.Any(profile =>
            (profile.Width == width && profile.Height == height) ||
            (profile.Width == height && profile.Height == width));

    internal static string SanitizeReceiverName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultReceiverName;
        var normalized = new string(value.Trim()
            .Where(character => character is >= ' ' and <= '~' &&
                character is not '[' and not ']' and not ';' and not '"')
            .Take(63)
            .ToArray())
            .Trim();
        return string.IsNullOrWhiteSpace(normalized) ? DefaultReceiverName : normalized;
    }

    internal static string? FindExecutable(string baseDirectory, string? overridePath = null) =>
        FindExecutable(WirelessReceiverBackend.Original, baseDirectory, overridePath);

    internal static string? FindExecutable(WirelessReceiverBackend backend,
        string baseDirectory, string? overridePath = null)
    {
        var runtime = GetRuntime(backend);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(overridePath.Trim().Trim('"'));
            if (File.Exists(expanded)) return Path.GetFullPath(expanded);
        }

        var candidates = runtime.Backend == WirelessReceiverBackend.Original
            ? new[]
            {
                Path.Combine(baseDirectory, runtime.RelativeDirectory, runtime.ExecutableName),
                Path.Combine(baseDirectory, runtime.ExecutableName),
            }
            : new[]
        {
            Path.Combine(baseDirectory, runtime.RelativeDirectory, runtime.ExecutableName),
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}

internal enum WirelessRuntimeProbeStatus
{
    Ready,
    CodeIntegrityBlocked,
    Incompatible,
    LoadFailed,
    TimedOut,
}

internal readonly record struct WirelessRuntimeProbeResult(
    WirelessRuntimeProbeStatus Status, int ErrorCode)
{
    internal bool Success => Status == WirelessRuntimeProbeStatus.Ready;

    internal static WirelessRuntimeProbeResult FromExitCode(int exitCode) => exitCode switch
    {
        0 => new(WirelessRuntimeProbeStatus.Ready, 0),
        40 => new(WirelessRuntimeProbeStatus.CodeIntegrityBlocked, exitCode),
        42 => new(WirelessRuntimeProbeStatus.Incompatible, exitCode),
        _ => new(WirelessRuntimeProbeStatus.LoadFailed, exitCode),
    };
}

internal sealed class WirelessReceiverService
{
    private readonly object _probeLock = new();
    private readonly object _availabilityLock = new();
    private readonly Dictionary<WirelessReceiverBackend, AvailabilitySnapshot> _availability = new();
    private readonly Func<string, bool> _verifyAvailability;

    private sealed record AvailabilitySnapshot(string Directory, string Metadata,
        bool Available, long CheckedAt);

    internal WirelessReceiverService(Func<string, bool>? availabilityVerifier = null)
    {
        _verifyAvailability = availabilityVerifier ??
            (directory => RuntimeBinaryIntegrity.VerifyWirelessDirectory(directory, out _));
    }

    internal string? ExecutablePath => GetExecutablePath(WirelessReceiverBackend.Original);

    internal string? GetExecutablePath(WirelessReceiverBackend backend)
    {
        var runtime = WirelessReceiverConfiguration.GetRuntime(backend);
        if (runtime.Backend == WirelessReceiverBackend.UxPlay &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(runtime.OverrideEnvironmentVariable)) &&
            UxPlayComponent.FindInstalledExecutable() is { } installed)
            return installed;
        return WirelessReceiverConfiguration.FindExecutable(runtime.Backend,
            AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(runtime.OverrideEnvironmentVariable));
    }

    internal string? GetExecutablePath(WirelessReceiverBackend backend,
        string baseDirectory, string? overridePath = null) =>
        WirelessReceiverConfiguration.FindExecutable(backend, baseDirectory, overridePath);

    internal bool IsAvailable => IsBackendAvailable(WirelessReceiverBackend.Original);

    internal bool IsBackendAvailable(WirelessReceiverBackend backend)
    {
        var runtime = WirelessReceiverConfiguration.GetRuntime(backend);
        var executable = GetExecutablePath(runtime.Backend);
        if (executable is null || !File.Exists(LaunchPaths(runtime.Backend, executable).Host)) return false;
        var directory = Path.GetDirectoryName(executable);
        if (directory is null) return false;
        lock (_availabilityLock)
        {
            var metadata = GetAvailabilityMetadata(directory, executable, runtime.RequiredRuntimeFiles);
            if (metadata is null) return false;
            if (!runtime.RequiresBundleIntegrity) return true;
            if (_availability.TryGetValue(runtime.Backend, out var cached) &&
                string.Equals(cached.Directory, directory, StringComparison.OrdinalIgnoreCase) &&
                cached.Metadata == metadata &&
                Stopwatch.GetElapsedTime(cached.CheckedAt) <
                    (cached.Available ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1)))
                return cached.Available;

            // This is only the frequently queried status display. A launch
            // always performs the fresh, full verification in ProbeRuntime.
            // Recheck file metadata so a replacement during hashing cannot
            // become a cached success for a different payload.
            var available = _verifyAvailability(directory);
            if (metadata != GetAvailabilityMetadata(directory, executable, runtime.RequiredRuntimeFiles))
                return false;
            _availability[runtime.Backend] = new(directory, metadata, available,
                Stopwatch.GetTimestamp());
            return available;
        }
    }

    private static string? GetAvailabilityMetadata(string directory, string executable,
        IReadOnlyList<string> requiredFiles)
    {
        try
        {
            var metadata = new System.Text.StringBuilder();
            foreach (var path in requiredFiles.Select(file => Path.Combine(directory, file)).Prepend(executable))
            {
                var file = new FileInfo(path);
                if (!file.Exists) return null;
                metadata.Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks)
                    .Append(':').Append(file.CreationTimeUtc.Ticks).Append(':')
                    .Append((int)file.Attributes).Append(';');
            }
            return metadata.ToString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Downloaded components can still contain a host that only accepts the
    // old preset pairs. Keep the verified engine and use this build's adapter.
    internal static (string Host, string? Engine) LaunchPaths(WirelessReceiverBackend backend, string executable)
    {
        var runtime = WirelessReceiverConfiguration.GetRuntime(backend);
        if (backend != WirelessReceiverBackend.UxPlay ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(runtime.OverrideEnvironmentVariable)))
            return (executable, null);
        var host = Path.Combine(AppContext.BaseDirectory, "Wireless", WirelessReceiverConfiguration.UxPlayExecutableName);
        return (host, Path.Combine(Path.GetDirectoryName(executable)!, "uxplay.exe"));
    }

    internal WirelessRuntimeProbeResult ProbeRuntime() =>
        ProbeRuntime(WirelessReceiverBackend.Original);

    internal WirelessRuntimeProbeResult ProbeRuntime(WirelessReceiverBackend backend) =>
        ProbeRuntime(backend, GetExecutablePath(backend));

    internal WirelessRuntimeProbeResult ProbeRuntime(WirelessReceiverBackend backend, string? executable)
    {
        var runtime = WirelessReceiverConfiguration.GetRuntime(backend);
        lock (_probeLock)
        {
            if (executable is null)
                return new(WirelessRuntimeProbeStatus.LoadFailed, -1);
            if (!UxPlayComponent.VerifyForLaunch(executable))
                return new(WirelessRuntimeProbeStatus.CodeIntegrityBlocked, 40);
            // A stopped receiver may have been upgraded or repaired since the
            // last launch. A prior successful probe cannot attest to today's
            // DLLs, executable or plugin set; each start gets a fresh preflight.
            var directory = Path.GetDirectoryName(executable);
            var integrityFailure = string.Empty;
            if (directory is null ||
                (runtime.RequiresBundleIntegrity &&
                    !RuntimeBinaryIntegrity.VerifyWirelessDirectory(directory, out integrityFailure)))
            {
                DiagnosticLogger.Info("wireless", "runtime_hash_mismatch",
                    ("backend", runtime.Backend.ToString()),
                    ("detail", integrityFailure ?? "runtime directory is unavailable"));
                return new(WirelessRuntimeProbeStatus.CodeIntegrityBlocked, 40);
            }
            try
            {
                if (runtime.Backend == WirelessReceiverBackend.UxPlay)
                {
                    // The component tree is immutable. The versioned variable
                    // takes precedence over the packaged host's GST_REGISTRY;
                    // keep GStreamer's mutable index outside the verified tree.
                    // GST_REGISTRY_UPDATE=no does not prevent its first write.
                    var registryRoot = Path.Combine(Updater.UpdateSettingsStore.UserDataDirectory,
                        "Cache", "GStreamer");
                    Directory.CreateDirectory(registryRoot);
                    var runtimeKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(directory).ToUpperInvariant())));
                    Environment.SetEnvironmentVariable("GST_REGISTRY_1_0",
                        Path.Combine(registryRoot, "uxplay-" + runtimeKey + ".bin"),
                        EnvironmentVariableTarget.Process);
                }
                var launch = LaunchPaths(backend, executable);
                var start = new ProcessStartInfo
                {
                    FileName = launch.Host,
                    WorkingDirectory = Path.GetDirectoryName(launch.Host)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add("--check-runtime");
                if (launch.Engine is not null)
                {
                    start.ArgumentList.Add("--uxplay");
                    start.ArgumentList.Add(launch.Engine);
                }
                using var process = Process.Start(start);
                if (process is null)
                    return new(WirelessRuntimeProbeStatus.LoadFailed, -1);
                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception error)
                    {
                        DiagnosticLogger.ExceptionOnce("wireless-probe-kill",
                            "wireless", "runtime_probe_kill_failed", error);
                    }
                    return new(WirelessRuntimeProbeStatus.TimedOut, -1);
                }
                var result = WirelessRuntimeProbeResult.FromExitCode(process.ExitCode);
                return result;
            }
            catch (Win32Exception error) when (IsCodeIntegrityError(error.NativeErrorCode))
            {
                DiagnosticLogger.ExceptionOnce("wireless-code-integrity", "wireless",
                    "runtime_probe_code_integrity_blocked", error,
                    ("native_error", error.NativeErrorCode));
                return new(WirelessRuntimeProbeStatus.CodeIntegrityBlocked,
                    error.NativeErrorCode);
            }
            catch (Win32Exception error)
            {
                DiagnosticLogger.ExceptionOnce("wireless-load", "wireless",
                    "runtime_probe_load_failed", error,
                    ("native_error", error.NativeErrorCode));
                return new(WirelessRuntimeProbeStatus.LoadFailed, error.NativeErrorCode);
            }
            catch (Exception error)
            {
                DiagnosticLogger.ExceptionOnce("wireless-probe", "wireless",
                    "runtime_probe_failed", error);
                return new(WirelessRuntimeProbeStatus.LoadFailed, -1);
            }
        }
    }

    internal static bool IsCodeIntegrityError(int errorCode) =>
        errorCode is 577 or 1260 ||
        errorCode is >= 4550 and <= 4559 ||
        errorCode is >= 4580 and <= 4583;

    internal static string DescribeProbeFailure(WirelessRuntimeProbeResult result) =>
        result.Status switch
        {
            WirelessRuntimeProbeStatus.CodeIntegrityBlocked =>
                LocalizationService.Get("WirelessRuntimeCodeIntegrityBlocked"),
            WirelessRuntimeProbeStatus.Incompatible =>
                LocalizationService.Get("WirelessRuntimeIncompatible"),
            WirelessRuntimeProbeStatus.TimedOut =>
                LocalizationService.Get("WirelessRuntimeProbeTimedOut"),
            _ => LocalizationService.Format("WirelessRuntimeLoadFailedFormat",
                result.ErrorCode),
        };
}
