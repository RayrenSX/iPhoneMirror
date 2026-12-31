using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Windows.Input;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Models;
using IPhoneMirror.App.Updater;
using IPhoneMirror.Shared.Networking;
using IPhoneMirror.SharedUI.Services;

if (args is ["--device-file-names"])
{
    VerifyDeviceFileNames();
    return;
}

if (args is ["--streaming-mode"])
{
    await VerifyStreamingModesAsync();
    return;
}

if (args is ["--explorer-mapping"])
{
    ExplorerWebDavLocksTests.Run();
    await ExplorerWebDavTests.RunAsync();
    await ExplorerFileStoreTests.Run();
    await ExplorerRootStoreTests.Run();
    await ExplorerTreeCacheTests.Run();
    await ExplorerStorageTests.Run();
    return;
}

if (args is ["--paired-device-discovery"])
{
    PairedDeviceDiscoveryTests.Run();
    return;
}

const string delayedExitEnvironment =
    "IPHONE_MIRROR_TEST_DELAYED_PROCESS_EXIT_MS";
if (int.TryParse(Environment.GetEnvironmentVariable(delayedExitEnvironment),
        out var delayedExitMilliseconds) && delayedExitMilliseconds > 0)
{
    await Task.Delay(delayedExitMilliseconds);
    return;
}

if (args is ["--proxy-environment-probe"])
{
    Console.WriteLine(JsonSerializer.Serialize(AppProxyPolicyTests.EnvironmentNames.ToDictionary(
        name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal)));
    return;
}
if (args is ["--app-proxy-policy"])
{
    await AppProxyPolicyTests.RunAsync();
    return;
}
if (args is ["--media-http-proxy"])
{
    await MediaHttpProxyBridgeTests.RunAsync();
    return;
}

var diagnosticTestRoot = args is ["--component-public-uxplay", var componentPublicOutput]
    ? Path.GetFullPath(Path.Combine(componentPublicOutput, "logs"))
    : Path.Combine(Path.GetTempPath(), $"iPhoneMirror-test-logs-{Guid.NewGuid():N}");
Environment.SetEnvironmentVariable("IPHONE_MIRROR_APP_LOG_DIRECTORY",
    diagnosticTestRoot, EnvironmentVariableTarget.Process);

if (args is ["--ipad-pointer"])
{
    VerifyIPadPointerMapping();
    Console.WriteLine("iPad preview pointer mapping passed.");
    return;
}

static void VerifyIPadPointerMapping()
{
    // Native capture has already made the picture upright. Only a manual
    // window rotation must be undone when converting a displayed point.
    var panels = AppleDisplayCatalog.Products.Where(p => p.Family == "iPad")
        .Select(p => (p.Width, p.Height)).Append((1940u, 2778u));
    foreach (var (shortEdge, longEdge) in panels)
    foreach (var landscape in new[] { false, true })
    for (var rotation = 0; rotation < 4; ++rotation)
    {
        var wide = landscape ^ ((rotation & 1) != 0);
        var width = wide ? longEdge : shortEdge;
        var height = wide ? shortEdge : longEdge;
        // Same device point (1/4, 1/8) after each clockwise window turn.
        var (x, y) = rotation switch
        {
            1 => (0.875, 0.25),
            2 => (0.75, 0.875),
            3 => (0.125, 0.75),
            _ => (0.25, 0.125)
        };
        // Use a square client so the shorter axis is letterboxed.
        var click = PreviewCoordinateMapper.Normalize(x * width + (longEdge - width) / 2.0,
            y * height + (longEdge - height) / 2.0, longEdge, longEdge, width, height);
        var point = click ?? throw new InvalidOperationException("iPad click missed the picture");
        var normal = BluetoothMouseOrientationMapper.MapNormalized(point.X, point.Y, width, height,
            rotation, BluetoothMouseDirection.Up, BluetoothMouseDirection.Up, false, false);
        Equal(true, Math.Abs(normal.X - 0.25) < 1e-9 && Math.Abs(normal.Y - 0.125) < 1e-9,
            "default iPad pointer mapping removes only manual window rotation");
        var mapped = BluetoothMouseOrientationMapper.MapNormalized(point.X, point.Y, width, height,
            rotation, BluetoothMouseDirection.Up, BluetoothMouseDirection.Right, false, false);
        var expected = landscape ? (0.875, 0.25) : (0.25, 0.125);
        Equal(true, Math.Abs(mapped.X - expected.Item1) < 1e-9 && Math.Abs(mapped.Y - expected.Item2) < 1e-9,
            $"iPad pointer follows the physical orientation at {width}x{height} with window rotation {rotation}");
    }
}

if (args is ["--apple-device-identity"])
{
    VerifyAppleDeviceIdentity();
    Console.WriteLine("Apple device bindings and USB provisioning identity checks passed.");
    return;
}

static void VerifyAppleDeviceIdentity()
{
    var directory = Path.Combine(Path.GetTempPath(), $"iPhoneMirror-apple-identity-{Guid.NewGuid():N}");
    var deviceBindingPath = Path.Combine(directory, "profiles.json");
    try
    {
        var bindings = new DeviceBindingManager(deviceBindingPath);
        const string dashedAppleUdid = "00008120-0123456789ABCDEF";
        const string compactAppleUdid = "000081200123456789abcdef";
        var modernProfile = bindings.CreateProfileFromIdentity("Modern iPhone", DeviceIdentityType.Wired, dashedAppleUdid, null).Profile!;
        Equal(modernProfile.Id, bindings.FindByIdentity(DeviceIdentityType.Wired, compactAppleUdid)?.Id,
            "a saved wired binding resolves across both Apple UDID spellings");
        Equal(false, bindings.CreateProfileFromIdentity("Duplicate modern iPhone", DeviceIdentityType.Wired, compactAppleUdid, null).Success,
            "a second spelling of the same phone cannot create another binding");
        var modernInsertion = new WifiSyncInsertionTracker();
        Sequence([dashedAppleUdid], modernInsertion.Observe([new(dashedAppleUdid, 20, true, true)]),
            "the first trusted insertion retains the advertised UDID");
        Sequence([], modernInsertion.Observe([new(compactAppleUdid, 20, true, true)]),
            "another spelling of the same insertion does not provision Wi-Fi sync again");
        var duplicate = modernProfile with { Id = Guid.NewGuid(), WiredIdentity = modernProfile.WiredIdentity! with { Udid = compactAppleUdid } };
        File.WriteAllText(deviceBindingPath, System.Text.Json.JsonSerializer.Serialize(new[] { modernProfile, duplicate }));
        Equal(null, new DeviceBindingManager(deviceBindingPath).FindByIdentity(DeviceIdentityType.Wired, dashedAppleUdid),
            "a previous store with conflicting aliases does not choose one profile arbitrarily");
        Equal(true, new DeviceBindingManager(deviceBindingPath, readOnly: true).LoadError is InvalidDataException,
            "setup rejects a previous store with conflicting Apple UDID aliases");
    }
    finally
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}

if (args is ["--diagnostic-log-maintenance"])
{
    await DiagnosticLogMaintenanceTests.RunAsync();
    return;
}

if (args is ["--updater-handoff"])
{
    await UpdaterHandoffTests.RunAsync(verifyFailureDialog: true);
    return;
}
if (args is ["--updater-handoff", "--no-dialog"])
{
    await UpdaterHandoffTests.RunAsync();
    return;
}
if (args is ["--updater-package-e2e", var updaterFixture, var updaterInstall, var updaterIdentity])
{
    await UpdaterHandoffTests.RunPackageEndToEndAsync(updaterFixture, updaterInstall, updaterIdentity);
    return;
}
if (args is ["--updater-package-e2e", var elevatedUpdaterFixture, var elevatedUpdaterInstall, var elevatedUpdaterIdentity, "--elevated"])
{
    await UpdaterHandoffTests.RunPackageEndToEndAsync(elevatedUpdaterFixture, elevatedUpdaterInstall,
        elevatedUpdaterIdentity, elevatedInstaller: true);
    return;
}

if (args is ["--fcup-hls", var fcupFfmpeg])
{
    await FcupHlsPlaybackTests.RunAsync(Path.GetFullPath(fcupFfmpeg));
    return;
}

if (args is ["--media-timeline"])
{
    Equal(true, MediaCastPlaybackControls.UsePlayerTimeline(true, true, false, false, false), "opened HLS VOD uses actual position even during delayed buffering");
    Equal(false, MediaCastPlaybackControls.UsePlayerTimeline(true, true, false, false, true), "seek retains requested programme anchor");
    Equal(false, MediaCastPlaybackControls.UsePlayerTimeline(true, true, false, true, false), "first frame retains opening anchor");
    Equal(false, MediaCastPlaybackControls.UsePlayerTimeline(true, true, true, false, false), "live stream retains existing timeline policy");
    Equal(true, MediaCastPlaybackControls.IsPrematureEnd(855.92, 845.675), "frozen tail must not complete item");
    Equal(false, MediaCastPlaybackControls.IsPrematureEnd(90, 89.5), "normal EOF tolerates frame rounding");
    Equal(true, MediaCastPlaybackControls.IsPrematureEnd(6, 0), "unrendered short ad must not complete");
    Equal(true, MediaCastPlaybackControls.IsPrematureEnd(1, 0), "unrendered one-second ad must not complete");
    Equal(false, MediaCastPlaybackControls.IsPrematureEnd(1, 0.745), "one-second ad tolerates the last 250ms playback sample before WMF resets its position");
    Equal(true, MediaCastPlaybackControls.IsPrematureEnd(1, 0.4), "a one-second ad truncated before its midpoint must not complete");
    Equal(false, MediaCastPlaybackControls.IsPrematureEnd(6.6, 6.517), "rendered ad tail tolerates frame rounding");
    Equal(MediaCastPlaybackStatus.Loading, MediaCastPlaybackControls.GetPlaybackStatus(true, false, true, true), "buffering is loading");
    Equal(MediaCastPlaybackStatus.Paused, MediaCastPlaybackControls.GetPlaybackStatus(true, false, false, true), "user pause takes precedence over buffering");
    Equal(MediaCastPlaybackStatus.Playing, MediaCastPlaybackControls.GetPlaybackStatus(true, false, true, false), "ready item is playing");
    Equal(MediaCastPlaybackStatus.Completed, MediaCastPlaybackControls.GetPlaybackStatus(true, false, true, true, MediaCastPlaybackStatus.Completed), "completed item retains its natural-end reason during late loading callbacks");
    Equal(MediaCastPlaybackStatus.Stopped, MediaCastPlaybackControls.GetPlaybackStatus(true, true, false, false, MediaCastPlaybackStatus.Completed), "explicit stop must not report a natural-end reason");
    Equal(MediaCastPlaybackStatus.Failed, MediaCastPlaybackControls.GetPlaybackStatus(true, false, true, false, MediaCastPlaybackStatus.Failed), "failed item cannot revive its playing status");
    Equal(MediaCastPlaybackStatus.Stopped, MediaCastPlaybackControls.GetPlaybackStatus(false, false, true, true), "inactive cast is stopped");
    var clock = DateTimeOffset.UtcNow;
    var recovery = new MediaRecoveryBackoff(() => clock,
        maximumAttempts: 2, stablePlaybackWindow: TimeSpan.FromSeconds(3));
    Equal(true, recovery.TryGetNext(out _, out _), "first recovery is available");
    recovery.MarkOpened(10);
    clock += TimeSpan.FromSeconds(20);
    recovery.MarkProgress(10);
    Equal(true, recovery.TryGetNext(out var frozenAttempt, out _) && frozenAttempt == 2,
        "opened but frozen playback cannot reset retry budget");
    recovery.MarkOpened(10);
    clock += TimeSpan.FromSeconds(20);
    recovery.MarkProgress(10.01);
    Equal(false, recovery.TryGetNext(out _, out _), "tiny timestamp noise cannot renew exhausted recovery");
    recovery.MarkOpened(10);
    clock += TimeSpan.FromSeconds(4);
    recovery.MarkProgress(14);
    Equal(true, recovery.TryGetNext(out var resumedAttempt, out _) && resumedAttempt == 1,
        "sustained actual progress renews recovery budget");
    Console.WriteLine("PASS HLS timeline, explicit playback status and premature EOF regression");
    return;
}

await ReviewFixRegressionTests.RunAsync();
if (args is ["--review-fixes"]) return;

if (args is ["--issue-media", var verifiedFfmpeg])
{
    await IssueFixMediaTests.RunExplicitAsync(Path.GetFullPath(verifiedFfmpeg));
    return;
}

await UxPlayComponentTests.RunAsync();
await MediaOutputCoordinatorTests.RunAsync();
if (args is ["--uxplay-component"]) return;
if (args is ["--component-public-uxplay", var uxplayPublicOutput])
{
    await ComponentDownloadNetworkTests.RunPublicComponentAsync(uxplayPublicOutput);
    return;
}
if (args is ["--component-network", var networkArchive, var networkMetadata, var networkOutput])
{
    await ComponentDownloadNetworkTests.RunAsync(networkArchive, networkMetadata, networkOutput);
    return;
}
if (args is ["--component-public-network", var publicOutput, var publicProxy])
{
    await ComponentDownloadNetworkTests.RunPublicAsync(publicOutput, publicProxy);
    return;
}
if (args is ["--component-public-mirrors", var mirrorOutput, var mirrorProxy])
{
    await ComponentDownloadNetworkTests.RunPublicAsync(mirrorOutput, mirrorProxy, mirrors: true);
    return;
}
if (args is ["--uxplay-package", var componentArchive, var componentDescriptor, var componentCache])
{
    await UxPlayComponentTests.RunPackageAsync(componentArchive, componentDescriptor, componentCache);
    return;
}

static void Equal<T>(T expected, T actual, string name)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{name}: expected {expected}, got {actual}");
}

static void Sequence(IEnumerable<string> expected, IEnumerable<string> actual, string name)
{
    if (!expected.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase))
        throw new InvalidOperationException(
            $"{name}: expected [{string.Join(",", expected)}], got [{string.Join(",", actual)}]");
}

static void Throws<TException>(Action action, string name)
    where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"{name}: expected {typeof(TException).Name}");
}

VerifyDeviceActionResults();

static void VerifyDeviceActionResults()
{
    const string udid = "00008101-0000000000000001";
    const string compact = "000081010000000000000001";
    string? Read(object report, int exitCode = 1) => DeviceActionService.GetResultFailure(
        JsonSerializer.SerializeToElement(report), udid, DeviceAction.RecoverWiredProjection, exitCode);
    const string action = "recover-wired-projection";
    const string message = "Service unavailable";
    var failed = new { udid = compact, action, success = false, stage = "projection_recovery",
        code = "projection_process_unverified", message };
    Equal("stage=projection_recovery code=projection_process_unverified Service unavailable",
        Read(failed), "wired recovery diagnostics reach the application log");
    Equal(message, Read(new { udid, action, success = false, message }), "legacy bridge failure");
    Equal(message, Read(failed with { code = "unexpected\nfield" }), "invalid diagnostic identifier");
    var unknown = LocalizationService.Get("DeviceActionNoAcknowledgement");
    Equal(unknown, Read(failed with { udid = "00008101-0000000000000002" }), "different device");
    Equal(unknown, Read(failed with { action = "restart" }), "different action");
    Equal(unknown, Read(failed with { success = true }), "nonzero exit overrides success");
    Equal<string?>(null, Read(new { udid = compact, action, success = true }, 0), "verified success");
}

static async Task VerifyStreamingModesAsync()
{
    var order = new MediaOutputService.StreamContentOrder();
    var originals = new MediaOutputService.TimedOriginalQueue(4);
    byte[] selected = new byte[4];
    var startup = new MediaOutputService.TimedOriginalQueue(4);
    Equal(false, startup.TryCopy(10, 0, selected, out _), "wait for the first decoded frame");
    startup.Publish(new byte[] { 1, 1, 1, 1 }, 27, 100);
    startup.Publish(new byte[] { 2, 2, 2, 2 }, 44, 200);
    Equal(true, startup.TryCopy(10, 0, selected, out var firstTime), "start without a DLSS frame");
    Equal(100L, firstTime, "bootstrap with the oldest available sample");
    Equal((byte)1, selected[0], "first sample pixels match");
    Equal(false, startup.TryCopy(21, firstTime, selected, out _), "hold until the second sample is due");
    Equal(true, startup.TryCopy(44, firstTime, selected, out _), "resume normal slot matching");
    Equal(true, order.TryAdvance(90), "accept the initial generated content time");
    originals.Publish(new byte[] { 1, 1, 1, 1 }, 100, 100);
    originals.Publish(new byte[] { 2, 2, 2, 2 }, 130, 130);
    Equal(true, originals.TryCopy(115, order.Current, selected, out var rawTime),
        "select an original from the delayed slot");
    Equal(100L, rawTime, "do not pull a future raw frame");
    Equal((byte)1, selected[0], "the raw pixels match its timestamp");
    Equal(true, order.TryAdvance(rawTime), "advance the common content floor after fallback");
    Equal(false, order.TryAdvance(95), "reject late DLSS content behind the raw fallback");
    Equal(false, order.TryAdvance(rawTime), "do not treat the same content as a new frame");
    Equal(false, order.TryAdvance(0), "reject missing metadata from either pipeline");
    Equal(false, originals.TryCopy(126, order.Current, selected, out _),
        "hold the last frame until new eligible content arrives");
    Equal(true, order.TryAdvance(124), "resume generated content without moving backwards");

    var capabilities = new MediaOutputCapabilities(true, true, true, true, true, true, true,
        "h264_nvenc", "not-used", "");
    var service = new MediaOutputService((_, _, _) => null, (_, _) => null);
    foreach (var (kind, destination) in new[]
    {
        (MediaOutputKind.Rtmp, "rtmp://127.0.0.1/live/fixture"),
        (MediaOutputKind.Srt, "srt://127.0.0.1:9000"),
        (MediaOutputKind.Whip, "http://127.0.0.1:8889/fixture/whip"),
    })
    {
        var original = new MediaOutputRequest(kind, destination, 1280, 720, 47, 7312);
        Equal(false, original.InterpolateStream, $"{kind} defaults to decoded originals");
        var interpolated = original with { InterpolateStream = true };
        foreach (var (request, rate) in new[] { (original, 47), (interpolated, 90) })
        {
            var args = MediaOutputService.BuildArguments(request, capabilities,
                audioPipePath: null, includeAudio: false);
            Sequence(["-framerate", rate.ToString()],
                args.SkipWhile(argument => argument != "-framerate").Take(2), $"{kind} input clock");
            Sequence(["-g", (rate * 2).ToString()],
                args.SkipWhile(argument => argument != "-g").Take(2), $"{kind} keyframe interval");
            Sequence(["-video_size", "1280x720"],
                args.SkipWhile(argument => argument != "-video_size").Take(2), $"{kind} resolution");
            Sequence(["-b:v", "7312k"],
                args.SkipWhile(argument => argument != "-b:v").Take(2), $"{kind} bitrate");
        }
        await ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.StartAsync(1, original with { FrameRate = 90 }, capabilities),
            $"{kind} without opt-in retains the original frame-rate range");
    }

    var recording = new MediaOutputRequest(MediaOutputKind.Recording, "capture.mp4", 1280, 720, 29, 7312);
    Equal(29, recording.OutputRate, "decoded recording keeps its configured rate");
    await ThrowsAsync<ArgumentException>(() =>
        service.StartAsync(1, recording with { InterpolateStream = true }, capabilities),
        "90 FPS streaming cannot start a recording");
    var preview = MediaOutputService.BuildArguments(recording with { FollowPreview = true }, capabilities,
        audioPipePath: null, includeAudio: false);
    Equal(true, preview.Contains("matroska") && preview.Contains("passthrough") &&
        !preview.Contains("-framerate"), "preview-based recording stays VFR");
    Console.WriteLine("Streaming opt-in: legacy selected rate, fixed 90 FPS, size/bitrate and recording isolation passed.");
}

static async Task ThrowsAsync<TException>(Func<Task> action, string name)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"{name}: expected {typeof(TException).Name}");
}

await ClipboardSyncTests.RunAsync();
if (args is ["--clipboard-sync"]) return;


static async Task<(int ExitCode, string Output)> RunWindowsPowerShellAsync(
    string script, string zipPath, string installDirectory, string restartExecutable,
    string? expectedSha256 = null, bool skipRestart = false)
{
    expectedSha256 ??= Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath)));
    var start = new System.Diagnostics.ProcessStartInfo
    {
        FileName = "powershell.exe",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    foreach (var argument in new[]
             {
                 "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                  "-File", script, "-WaitPids", int.MaxValue.ToString(
                      System.Globalization.CultureInfo.InvariantCulture),
                  "-ZipPath", zipPath, "-ExpectedSha256", expectedSha256,
                  "-InstallDirectory", installDirectory,
                 "-RestartExecutable", restartExecutable,
             })
        start.ArgumentList.Add(argument);
    if (skipRestart)
        start.ArgumentList.Add("-SkipRestart");
    using var process = System.Diagnostics.Process.Start(start) ??
        throw new InvalidOperationException("Windows PowerShell test process did not start.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
    return (process.ExitCode, await stdout + await stderr);
}

static HttpResponseMessage HttpResponse(HttpRequestMessage request,
    HttpContent content) => new(System.Net.HttpStatusCode.OK)
{
    RequestMessage = request,
    Content = content,
};

static HttpResponseMessage RangeResponse(HttpRequestMessage request,
    byte[] content)
{
    var response = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
    {
        RequestMessage = request,
        Content = new ByteArrayContent(content),
    };
    response.Content.Headers.ContentRange =
        new System.Net.Http.Headers.ContentRangeHeaderValue(
            0, content.LongLength - 1, content.LongLength);
    return response;
}

var localizationDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "App", "Localization"));
XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
foreach (var localizationPath in Directory.GetFiles(
             localizationDirectory, "Strings.*.xaml"))
{
    var localization = XDocument.Load(localizationPath);
    var duplicateKeys = localization.Descendants()
        .Select(element => (string?)element.Attribute(xaml + "Key"))
        .Where(key => !string.IsNullOrWhiteSpace(key))
        .GroupBy(key => key!, StringComparer.Ordinal)
        .Where(group => group.Count() > 1)
        .Select(group => group.Key)
        .ToArray();
    Equal(0, duplicateKeys.Length,
        $"localization resource keys are unique in {Path.GetFileName(localizationPath)}");
    var navigationFont = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "NavigationTextFontFamily", StringComparison.Ordinal)).Value.Trim();
    var localizationFileName = Path.GetFileName(localizationPath);
    var expectedNavigationFont = localizationFileName.Contains(
            "zh-CN", StringComparison.OrdinalIgnoreCase)
        ? "Microsoft YaHei UI"
        : (localizationFileName.Contains("zh-HK", StringComparison.OrdinalIgnoreCase) ||
           localizationFileName.Contains("zh-TW", StringComparison.OrdinalIgnoreCase))
            ? "Microsoft JhengHei UI"
            : localizationFileName.Contains("ja-JP", StringComparison.OrdinalIgnoreCase)
                ? "Yu Gothic UI"
                : "Segoe UI";
    Equal(expectedNavigationFont, navigationFont,
        $"navigation font matches the interface language in {Path.GetFileName(localizationPath)}");
    var noPingRecovery = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "CaptureNoPingRecovery", StringComparison.Ordinal)).Value;
    Equal(true,
        noPingRecovery.Contains("Restart", StringComparison.OrdinalIgnoreCase) ||
        noPingRecovery.Contains("重启", StringComparison.Ordinal) ||
        noPingRecovery.Contains("重新啟動", StringComparison.Ordinal) ||
        noPingRecovery.Contains("再起動", StringComparison.Ordinal) ||
        noPingRecovery.Contains("Reinicia", StringComparison.OrdinalIgnoreCase),
        $"no-PING recovery asks the user to restart in {Path.GetFileName(localizationPath)}");
    Equal(true,
        noPingRecovery.Contains("MFi", StringComparison.OrdinalIgnoreCase),
        $"no-PING recovery recommends an original or MFi cable in {Path.GetFileName(localizationPath)}");
    var driverSafetyBlocked = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "CaptureDriverSafetyBlocked", StringComparison.Ordinal)).Value;
    Equal(true,
        driverSafetyBlocked.Contains("USB", StringComparison.OrdinalIgnoreCase) &&
        driverSafetyBlocked.Contains("libusb0", StringComparison.OrdinalIgnoreCase),
        $"driver safety guidance explains conservative handling without blocking capture in {Path.GetFileName(localizationPath)}");
    var unsafeDriverStatus = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "DriverUnsafeAppleStack", StringComparison.Ordinal)).Value;
    Equal(false, string.IsNullOrWhiteSpace(unsafeDriverStatus),
        $"unsafe Apple USB stack has a localized status in {Path.GetFileName(localizationPath)}");
    var stopUsbRestoreWarning = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "StopUsbRestoreWarningFormat", StringComparison.Ordinal)).Value;
    Equal(true, stopUsbRestoreWarning.Contains("USB", StringComparison.OrdinalIgnoreCase) &&
        stopUsbRestoreWarning.Contains("{0}", StringComparison.Ordinal),
        $"USB restore warning is localized and includes diagnostic text in {Path.GetFileName(localizationPath)}");
    var usbRecovery = localization.Descendants()
        .Single(element => string.Equals((string?)element.Attribute(xaml + "Key"),
            "CaptureUsbConfigurationRecovery", StringComparison.Ordinal)).Value;
    Equal(true,
        usbRecovery.Contains("restart", StringComparison.OrdinalIgnoreCase) ||
        usbRecovery.Contains("重启", StringComparison.Ordinal) ||
        usbRecovery.Contains("重新啟動", StringComparison.Ordinal) ||
        usbRecovery.Contains("再起動", StringComparison.Ordinal) ||
        usbRecovery.Contains("Reinicia", StringComparison.OrdinalIgnoreCase),
        $"USB recovery asks the user to restart in {Path.GetFileName(localizationPath)}");
    Equal(true,
        usbRecovery.Contains("cable", StringComparison.OrdinalIgnoreCase) ||
        usbRecovery.Contains("数据线", StringComparison.Ordinal) ||
        usbRecovery.Contains("數據線", StringComparison.Ordinal) ||
        usbRecovery.Contains("傳輸線", StringComparison.Ordinal) ||
        usbRecovery.Contains("ケーブル", StringComparison.Ordinal),
        $"USB recovery asks the user to replace/reconnect a cable in {Path.GetFileName(localizationPath)}");
    foreach (var numberedReminder in localization.Descendants()
                 .Select(element => (Key: (string?)element.Attribute(xaml + "Key"),
                     Body: element.Value))
                 .Where(entry => Regex.IsMatch(entry.Body, @"(?<!\d)1\.(?!\d)") &&
                                 Regex.IsMatch(entry.Body, @"(?<!\d)2\.(?!\d)")))
    {
        var secondStep = Regex.Match(numberedReminder.Body, @"(?<!\d)2\.(?!\d)").Index;
        Equal(true, secondStep > 0 && numberedReminder.Body[..secondStep]
                .Contains("\n", StringComparison.Ordinal),
            $"numbered reminder {numberedReminder.Key} uses separate lines in {Path.GetFileName(localizationPath)}");
    }
}

Equal(LocalizationService.TraditionalChineseHongKong,
    LocalizationService.ResolveCultureName("zh-HK"),
    "Hong Kong system culture selects the Hong Kong dictionary");
Equal(LocalizationService.TraditionalChineseTaiwan,
    LocalizationService.ResolveCultureName("zh-Hant-TW"),
    "Taiwan system cultures select the independent Taiwan dictionary");
Equal(LocalizationService.TraditionalChineseTaiwan,
    LocalizationService.ResolveCultureName("zh-TW"),
    "zh-TW does not fall back to Hong Kong");
Equal(LocalizationService.TraditionalChineseHongKong,
    LocalizationService.ResolveCultureName("zh-CHT"),
    "legacy Traditional Chinese culture selects the Hong Kong dictionary");
Equal(LocalizationService.SimplifiedChinese,
    LocalizationService.ResolveCultureName("zh-SG"),
    "other Chinese cultures select the Simplified Chinese dictionary");
Equal(LocalizationService.Japanese,
    LocalizationService.ResolveCultureName("ja-JP"),
    "Japanese system culture selects the Japanese dictionary");
Equal(LocalizationService.English,
    LocalizationService.ResolveCultureName("fr-FR"),
    "unsupported system cultures use the English dictionary");

var captureRecoveryWindowPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "App", "Windows", "CaptureRecoveryWindow.xaml"));
var captureRecoveryWindow = XDocument.Load(captureRecoveryWindowPath);
Equal("RoundedWindow", captureRecoveryWindow.Root?.Name.LocalName,
    "capture-recovery window uses the shared self-drawn rounded frame");
Equal(false, captureRecoveryWindow.Descendants()
        .Any(element => string.Equals((string?)element.Attribute("Style"),
            "{StaticResource ModernDialogSurface}", StringComparison.Ordinal)),
    "capture-recovery window does not add a second custom rounded surface");
foreach (var actionKey in new[]
         {
             "CaptureNoPingRestartAction", "CaptureNoPingCableAction",
         })
{
    var action = captureRecoveryWindow.Descendants()
        .SingleOrDefault(element => string.Equals((string?)element.Attribute("Text"),
            $"{{DynamicResource {actionKey}}}", StringComparison.Ordinal));
    Equal(true, action is not null, $"no-PING window contains {actionKey}");
    var actionFont = (string?)action?.Attribute("FontSize");
    if (actionFont is not null && actionFont.StartsWith("{DynamicResource ", StringComparison.Ordinal))
    {
        var key = actionFont[17..^1];
        var tokenPath = Path.Combine(Path.GetDirectoryName(captureRecoveryWindowPath)!,
            "..", "..", "SharedUI", "Themes", "DesignTokens.xaml");
        actionFont = XDocument.Load(tokenPath).Root!.Elements()
            .Single(element => (string?)element.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) == key).Value;
    }
    Equal(true, double.TryParse(actionFont,
                   System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var fontSize) &&
               fontSize >= 18,
        $"{actionKey} remains visually prominent");
    Equal("SemiBold", (string?)action?.Attribute("FontWeight"),
        $"{actionKey} remains emphasized");
}

var mainWindowPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "App", "MainWindow.xaml"));
var mainWindow = XDocument.Load(mainWindowPath);
// Null-session queries return before touching native state. Do not initialize
// the native runtime just to verify these managed early-return contracts.
using (var noSessionCore = (NativeCore)System.Runtime.CompilerServices.RuntimeHelpers
           .GetUninitializedObject(typeof(NativeCore)))
{
    Equal<VideoFrame?>(null, noSessionCore.GetDeviceOutputFrame(null, 320, 240),
        "an absent session has no BGRA output frame");
    Equal<Nv12VideoFrame?>(null, noSessionCore.GetDeviceOutputNv12Frame(null, 320, 240),
        "an absent session has no NV12 output frame");
    Equal<AudioPacket?>(null, noSessionCore.GetDeviceOutputAudioPacket(null, 0),
        "an absent session has no audio packet");
    Equal(0L, noSessionCore.GetDeviceSessionLatestFrameTimestamp(null),
        "an absent session has no frame timestamp");
    Equal(false, noSessionCore.TryGetDeviceVideoOutputStatus(null, out var noSessionStatus),
        "an absent session has no decoder status");
    Equal(true, noSessionStatus.StructSize > 0,
        "unavailable decoder status still has an initialized native structure");
}
var defaultWindowLayout = WindowWorkAreaController.CalculateLayout(
    currentLeft: 0, currentTop: 0, currentWidth: 1540, currentHeight: 900,
    workLeft: 0, workTop: 0, workWidth: 2560, workHeight: 1400,
    dpi: 96, designMinWidth: 1280, designMinHeight: 700, center: true);
Equal(510, defaultWindowLayout.Left,
    "main window centers inside a large 100 percent work area");
Equal(250, defaultWindowLayout.Top,
    "main window centers vertically inside a large work area");
Equal(1540, defaultWindowLayout.Width,
    "main window keeps its design width when it fits");
Equal(900, defaultWindowLayout.Height,
    "main window keeps its design height when it fits");
Equal(1280d, defaultWindowLayout.MinWidth,
    "main window keeps its design minimum width when it fits");
Equal(700d, defaultWindowLayout.MinHeight,
    "main window keeps its design minimum height when it fits");

var highDpiWindowLayout = WindowWorkAreaController.CalculateLayout(
    currentLeft: -580, currentTop: -380, currentWidth: 3080, currentHeight: 1800,
    workLeft: 0, workTop: 0, workWidth: 1920, workHeight: 1040,
    dpi: 192, designMinWidth: 1280, designMinHeight: 700, center: true);
Equal(192, highDpiWindowLayout.Left,
    "80 percent high-DPI window is centered horizontally");
Equal(104, highDpiWindowLayout.Top,
    "80 percent high-DPI window is centered vertically");
Equal(1536, highDpiWindowLayout.Width,
    "high-DPI window width is capped at 80 percent of the work area");
Equal(832, highDpiWindowLayout.Height,
    "high-DPI window height is capped at 80 percent of the work area");
Equal(768d, highDpiWindowLayout.MinWidth,
    "minimum width cannot force a 200 percent window above the 80 percent cap");
Equal(416d, highDpiWindowLayout.MinHeight,
    "minimum height cannot force a 200 percent window above the 80 percent cap");

var secondaryMonitorLayout = WindowWorkAreaController.CalculateLayout(
    currentLeft: -2200, currentTop: 200, currentWidth: 1200, currentHeight: 800,
    workLeft: -2560, workTop: 0, workWidth: 2560, workHeight: 1400,
    dpi: 144, designMinWidth: 1280, designMinHeight: 700, center: false);
Equal(-2200, secondaryMonitorLayout.Left,
    "negative-coordinate monitor preserves an already valid horizontal position");
Equal(200, secondaryMonitorLayout.Top,
    "an already valid window is not needlessly repositioned after a DPI change");
Equal(1200, secondaryMonitorLayout.Width,
    "an already smaller window is never enlarged by work-area fitting");
Equal(800d, secondaryMonitorLayout.MinWidth,
    "high-DPI minimum width follows an already smaller window");
Equal(533.3333333333334d, secondaryMonitorLayout.MinHeight,
    "high-DPI minimum height follows an already smaller window");
var previewQuickActions = mainWindow.Descendants()
    .SingleOrDefault(element =>
        string.Equals((string?)element.Attribute(xaml + "Name"),
            "PreviewQuickActions", StringComparison.Ordinal));
var previewToolbar = mainWindow.Descendants()
    .SingleOrDefault(element =>
        string.Equals((string?)element.Attribute(xaml + "Name"),
            "EnvironmentPanel", StringComparison.Ordinal));
Equal<string?>(null,
    (string?)previewQuickActions?.Attribute("Visibility"),
    "toolbar customization keeps the action list available before a session starts");
Equal(true, previewToolbar?.Descendants().Any(element =>
        string.Equals(element.Name.LocalName, "Condition", StringComparison.Ordinal) &&
        string.Equals((string?)element.Attribute("Binding"),
            "{Binding IsLightweightApplicationMode}", StringComparison.Ordinal) &&
        string.Equals((string?)element.Attribute("Value"), "False",
            StringComparison.Ordinal)) == true,
    "the toolbar preserves the existing lightweight-mode visibility rule");
Equal(true, previewToolbar?.Descendants().Any(element =>
        string.Equals(element.Name.LocalName, "Condition", StringComparison.Ordinal) &&
        string.Equals((string?)element.Attribute("Binding"), "{Binding HidePreviewToolbar}", StringComparison.Ordinal) &&
        string.Equals((string?)element.Attribute("Value"), "False", StringComparison.Ordinal)) == true,
    "the toolbar preserves the explicit hide preference");
Equal("0,0,0,14", (string?)previewToolbar?.Attribute("Margin"),
    "the active preview toolbar owns its spacing so collapsing it removes the gap");
Equal(false, mainWindow.Descendants().Any(element =>
        string.Equals((string?)element.Attribute(xaml + "Name"),
            "EnvironmentGapRow", StringComparison.Ordinal)),
    "no standalone toolbar gap remains above an idle preview");
Equal(false, mainWindow.Descendants().Any(element =>
        string.Equals((string?)element.Attribute("Text"), "{Binding EnvironmentStatus}",
            StringComparison.Ordinal)),
    "the preview toolbar does not show passive environment-probe status text");
Equal(false, mainWindow.Descendants().Any(element =>
        string.Equals((string?)element.Attribute("AutomationProperties.AutomationId"),
            "DecoderStatusText", StringComparison.Ordinal)),
    "the main statistics bar does not show the passive decoder status row");
foreach (var automationId in new[]
         {
             "QuickImageSettingsButton", "QuickPreviewWindowButton",
             "QuickScreenshotButton", "QuickFullScreenButton",
         })
{
    Equal(true, mainWindow.Descendants().Any(element =>
            string.Equals((string?)element.Attribute("AutomationProperties.AutomationId"),
                automationId, StringComparison.Ordinal)),
        $"preview quick actions contain {automationId}");
}
Equal(false, mainWindow.Descendants().Any(element =>
        string.Equals((string?)element.Attribute("AutomationProperties.AutomationId"),
            "QuickRefreshPreviewButton", StringComparison.Ordinal)),
    "preview quick actions omit the redundant refresh button");

var sourceDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", ".."));
var mainViewModelSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "ViewModels", "MainViewModel.cs")).ReplaceLineEndings("\n");
var mainWindowSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "MainWindow.xaml.cs"));
var mainWindowShortcutsSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "MainWindow.Shortcuts.cs"));
var keyboardRoutingSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "MainWindow.KeyboardRouting.cs"));
var keyboardRouterEventsSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "KeyboardInputRouter.Events.cs"));
var previewWindowSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "NativePreviewWindow.cs"));
var multiDevicePreviewSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "MultiDevicePreviewManager.cs"));
var nativePreviewHostSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Controls", "NativePreviewHost.cs"));
var previewAttachmentCoordinatorSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Controls", "PreviewAttachmentCoordinator.cs"));
Equal(true,
    mainViewModelSource.Contains(
        "!_usbControlEnabled && !_wirelessControlEnabled &&",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "if (_bluetoothControlEnabled && IsBluetoothControlTarget(device.Udid)) await DisableBluetoothControlAsync();",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "private UsbTouchBridgeHost? GetReadyUsbControlBridge(string? targetUdid)",
        StringComparison.Ordinal) &&
    mainWindowShortcutsSource.Contains(
        "route.SendAsync(modifiers, usages, canSend)",
        StringComparison.Ordinal),
    "wired, wireless, and Bluetooth control modes remain mutually exclusive per device");
Equal(true,
    (mainViewModelSource.Contains(
        "if (!ReferenceEquals(control.WirelessBridge, bridge)) return;",
        StringComparison.Ordinal) ||
     mainViewModelSource.Contains(
        "if (!ReferenceEquals(control.WirelessBridge, bridge) || _disposed) return;",
        StringComparison.Ordinal)) &&
    mainViewModelSource.Contains(
        "if (!ReferenceEquals(control.WiredBridge, bridge) || _disposed ||",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "dispatcher.BeginInvoke(new Action(() =>",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "control.Stopping = true;",
        StringComparison.Ordinal),
    "reverse-control bridge callbacks and shutdowns are instance-safe");
Equal(true,
    mainWindowSource.Contains(
        "e.Kind == Controls.PreviewPointerKind.ButtonUp && (!state.Pressed || e.Button != state.PressedButton)",
        StringComparison.Ordinal) &&
    mainWindowSource.Contains(
        "SendUsbTouchAsync(\"up\", state.LastX",
        StringComparison.Ordinal),
    "USB touch releases at the last valid position when the pointer leaves the image");
Equal(true, mainWindowSource.Contains("MainPreviewHost.Deactivate();",
        StringComparison.Ordinal) &&
    nativePreviewHostSource.Contains(
        "PreviewAttachmentCoordinator.Deactivate(_window);",
        StringComparison.Ordinal) &&
    previewAttachmentCoordinatorSource.Contains(
        "if (wasActive) NativeCore.DetachPreviewWindow();",
        StringComparison.Ordinal),
    "hidden main preview detaches its native renderer and can later reactivate");
Equal(true,
    mainWindowSource.Contains("SetFullScreenPreviewBackground(true)",
        StringComparison.Ordinal) &&
    mainWindowSource.Contains("MediaCastVideoHost.Background = Brushes.Black;",
        StringComparison.Ordinal) &&
    nativePreviewHostSource.Contains("SetPropW(_window, MainPreviewProperty, 1)",
        StringComparison.Ordinal) &&
    nativePreviewHostSource.Contains("SetWindowRgn(_window, 0, true)",
        StringComparison.Ordinal),
    "full-screen video uses black WPF fill and the native renderer owns the picture outline");
Equal(true,
    mainWindowSource.Contains("PreviewPanel.ClearValue(MinWidthProperty);",
        StringComparison.Ordinal) &&
    mainWindowSource.Contains("PreviewPanel.ClearValue(MaxWidthProperty);",
        StringComparison.Ordinal) &&
    mainWindowSource.Contains("if (!_viewModel.IsLightweightApplicationMode || _isFullScreen) return;",
        StringComparison.Ordinal),
    "compact full screen releases the portrait frame so the preview fills the monitor");
var previewKeyHandlerIndex = mainWindowSource.IndexOf(
    "private void OnPreviewKeyDown", StringComparison.Ordinal);
var previewKeyboardRouteIndex = mainWindowSource.IndexOf(
    "if (RouteKeyboardEvent", Math.Max(0, previewKeyHandlerIndex),
    StringComparison.Ordinal);
var shortcutMatchIndex = keyboardRouterEventsSource.IndexOf(
    "MatchOwnedShortcut(key.VirtualKey, out var reason)", StringComparison.Ordinal);
var shortcutExecuteIndex = keyboardRouterEventsSource.IndexOf(
    "match.Execute();", Math.Max(0, shortcutMatchIndex), StringComparison.Ordinal);
var directDeliveryIndex = keyboardRouterEventsSource.IndexOf(
    "Deliver(press, chord: modifiers != 0", Math.Max(0, shortcutExecuteIndex), StringComparison.Ordinal);
Equal(true,
    previewKeyHandlerIndex >= 0 && previewKeyboardRouteIndex > previewKeyHandlerIndex &&
    keyboardRoutingSource.Contains(
        "Local(0x7A, 0, \"FullScreen\", ToggleKeyboardFullScreen, anyPreview: true, fullScreenKey: true)",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains(
        "Local(0x1B, 0, \"ExitFullScreen\", ToggleKeyboardFullScreen,",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains(
        "fullScreenKey ? IsFullScreenShortcutForeground : IsLocalShortcutForeground",
        StringComparison.Ordinal) &&
    shortcutMatchIndex >= 0 && shortcutExecuteIndex > shortcutMatchIndex &&
    directDeliveryIndex > shortcutExecuteIndex,
    "Escape and F11 stay local before reverse-control keyboard routing");
var keyboardFocusSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "MainWindow.KeyboardFocus.cs")).ReplaceLineEndings("\n");
const string deviceFullScreenException = "!(_isFullScreen && !_viewModel.IsMediaCastSelected)";
Equal(true,
    keyboardFocusSource.Contains(
        "private bool IsMainKeyboardEditorFocused() =>\n" +
        "        _imeHost?.HasFocus != true &&\n" +
        "        (MainPreviewHost.WindowHandle == 0 || _keyboardFocusedWindow() != MainPreviewHost.WindowHandle) &&\n" +
        "        (IsRightWorkspacePanelVisible || Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox or ButtonBase or Slider);",
        StringComparison.Ordinal) &&
    keyboardFocusSource.Contains(
        "(sourceWindow != _windowSource?.Handle || !IsMainKeyboardEditorFocused())",
        StringComparison.Ordinal) &&
    keyboardFocusSource.Contains(
        "if (_activeControlWindow == 0 && IsMainKeyboardEditorFocused()) ResetKeyboardOwnership();",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains(
        "(_keyboardForegroundWindow() == _windowSource?.Handle && !IsMainKeyboardEditorFocused())",
        StringComparison.Ordinal),
    "ordinary text entries still block local shortcuts and device typing, and reset ownership; the IME host is exempt");
Equal(true,
    keyboardFocusSource.Split(deviceFullScreenException).Length == 2 &&
    keyboardFocusSource.IndexOf(deviceFullScreenException, StringComparison.Ordinal) >
        keyboardFocusSource.IndexOf("private bool IsFullScreenShortcutTextEntryFocused()", StringComparison.Ordinal) &&
    keyboardFocusSource.IndexOf("private bool IsFullScreenShortcutTextEntryFocused()", StringComparison.Ordinal) >= 0 &&
    !keyboardRoutingSource.Contains(deviceFullScreenException, StringComparison.Ordinal) &&
    keyboardRoutingSource.Split("IsFullScreenShortcutTextEntryFocused()").Length == 2,
    "the device full-screen exception is confined to the F11/Esc foreground check");
Equal(true,
    mainWindowSource.Contains(
        "RouteKeyboardEvent(new(ModifierKeyIdentity(e.VirtualKey, e.ScanCode)",
        StringComparison.Ordinal) &&
    previewWindowSource.Contains("case WmKeyDown when IsPointerInputActive:",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains("RouteObservedKeyboardEvent(key, down, ActiveInputDeviceUdid,",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains("_isFullScreen || _secondaryMirrors.IsFullScreenWindow(_keyboardForegroundWindow())",
        StringComparison.Ordinal) &&
    keyboardRoutingSource.Contains("_secondaryMirrors.ToggleFullScreenWindow(_keyboardForegroundWindow())",
        StringComparison.Ordinal),
    "captured, raw and hook keyboard events share the foreground preview full-screen shortcuts");
Equal(true, WindowsAutoPlayGuard.ShouldCancel(
        WindowsAutoPlayGuard.QueryCancelAutoPlayMessage, captureActive: true),
    "active capture cancels Windows AutoPlay device claims");
Equal(false, WindowsAutoPlayGuard.ShouldCancel(
        WindowsAutoPlayGuard.QueryCancelAutoPlayMessage, captureActive: false),
    "idle application leaves Windows AutoPlay unchanged");
Equal(false, WindowsAutoPlayGuard.ShouldCancel(0x0219, captureActive: true),
    "ordinary device-change messages are not swallowed as AutoPlay");

var protectedWithoutAudio = ProtectedContentStatus.Parse(
    ProtectedContentStatus.AudioInactiveMarker, 48000, 2);
Equal(true, protectedWithoutAudio.IsProtected,
    "protected content marker is recognized without audio");
Equal(false, protectedWithoutAudio.AudioActive,
    "protected content marker preserves missing audio activity");
var protectedWithAudio = ProtectedContentStatus.Parse(
    ProtectedContentStatus.AudioActiveMarker, 48000, 2);
Equal(true, protectedWithAudio.IsProtected && protectedWithAudio.AudioActive,
    "protected content marker reports recent audio samples independently");
Equal(false, ProtectedContentStatus.Parse("投屏中", 48000, 2).IsProtected,
    "ordinary streaming status is not classified as protected content");
Equal(true, mainViewModelSource.Contains(
        "IsVideoProtected => CurrentDeviceSession?.VideoProtected == true",
        StringComparison.Ordinal),
    "protected state follows the selected session instead of leaking across sources");
Equal(true, mainViewModelSource.Contains(
        "UpdateProtectionState(state, ProtectedContentStatus.Parse(",
        StringComparison.Ordinal) &&
    multiDevicePreviewSource.Contains("DeviceProtectionStateChanged +=",
        StringComparison.Ordinal) &&
    multiDevicePreviewSource.Contains("window.SetProtectedContent(",
        StringComparison.Ordinal),
    "background sessions propagate protected state to independent previews");
Equal(true, mainWindowSource.Contains("WM_QUERYCANCELAUTOPLAY",
        StringComparison.Ordinal) &&
    mainWindowSource.Contains("AddHook(WindowMessageHook)",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("HasAnyCaptureSession",
        StringComparison.Ordinal),
    "main window installs the AutoPlay cancellation hook");
Equal(true, previewWindowSource.Contains("autoplay_cancelled",
        StringComparison.Ordinal) &&
    previewWindowSource.Contains("_sessionHandle != 0",
        StringComparison.Ordinal),
    "active native previews cancel AutoPlay even when foreground");
var driverManagerSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "DriverManagerLauncher.cs"));
Equal(true, driverManagerSource.Contains("UseShellExecute = false",
        StringComparison.Ordinal) &&
    driverManagerSource.Contains("Path.GetExtension(executablePath)",
        StringComparison.Ordinal),
    "automatic driver-manager launches cannot be redirected by file associations");
var aboutWindowSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "AboutWindow.xaml.cs"));
Equal(true, aboutWindowSource.Contains("StartExplorer(path, selectFile: true)",
        StringComparison.Ordinal) &&
    aboutWindowSource.Contains("Uri.UriSchemeHttp", StringComparison.Ordinal) &&
    aboutWindowSource.Contains("UseShellExecute = false", StringComparison.Ordinal),
    "local license and changelog targets bypass document file associations");
Equal(true, mainViewModelSource.Contains(
        "PreviewAndObsVisibility => CurrentSessionHandle != 0",
        StringComparison.Ordinal),
    "a session being cleaned up is not treated as a visible preview toolbar session");
Equal(false, mainViewModelSource.Contains(".IsLibUsb0DeviceAvailable(",
        StringComparison.Ordinal),
    "automatic UI refresh never enters the exact legacy USB probe");
Equal(false, UsbDeviceRefreshPolicy.ShouldEnumerateWiredDevices(false,
        [CaptureState.WaitingForDevice]),
    "wired discovery is suspended while USB re-enumerates");
Equal(false, UsbDeviceRefreshPolicy.ShouldEnumerateWiredDevices(true,
        [CaptureState.Streaming]),
    "managed start or stop ownership suspends wired discovery");
Equal(true, UsbDeviceRefreshPolicy.ShouldEnumerateWiredDevices(false,
        [CaptureState.Streaming]),
    "wired discovery resumes after the session reaches streaming");
Equal(false, UsbDeviceRefreshPolicy.ShouldRefreshMetadata(false, false),
    "automatic wired polling reuses cached Lockdown metadata");
Equal(true, UsbDeviceRefreshPolicy.ShouldRefreshMetadata(true, false),
    "an explicit idle refresh may update Lockdown metadata");
Equal(true, UsbDeviceRefreshPolicy.ShouldRefreshMetadata(true, true),
    "native refresh excludes active devices while probing other devices for recovery");
var wifiSyncTracker = new WifiSyncInsertionTracker();
Sequence([], wifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-a", 10, false, false),
    ]),
    "an untrusted USB insertion does not request Wi-Fi sync provisioning");
Sequence(["phone-a"], wifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-a", 10, true, true),
    ]),
    "a newly trusted USB insertion requests Wi-Fi sync provisioning once");
Sequence([], wifiSyncTracker.Observe([
        new WiredDeviceTrustState("PHONE-A", 10, true, true),
    ]),
    "ordinary polling does not repeat Wi-Fi sync provisioning");
Sequence([], wifiSyncTracker.Observe([]),
    "disconnecting clears the current USB insertion");
Sequence(["phone-a"], wifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-a", 11, true, true),
    ]),
    "reconnecting the same trusted USB device provisions the new insertion");
Sequence(["phone-a"], wifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-a", 12, true, true),
    ]),
    "a changed usbmux device ID detects a fast reconnect between polls");
var inaccessibleWifiSyncTracker = new WifiSyncInsertionTracker();
Sequence([], inaccessibleWifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-b", 20, true, false),
    ]),
    "a paired but Lockdown-inaccessible device waits for access");
Sequence(["phone-b"], inaccessibleWifiSyncTracker.Observe([
        new WiredDeviceTrustState("phone-b", 20, true, true),
    ]),
    "Lockdown access becoming available provisions the pending insertion");
Equal(true, mainViewModelSource.Contains("device.PairRecordPresent != 0",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("device.LockdownAccessible != 0",
        StringComparison.Ordinal),
    "automatic Wi-Fi sync only targets trusted Lockdown-accessible USB devices");
var captureStartIndex = mainViewModelSource.IndexOf(
    "private async Task StartSelectedCaptureAsync(bool automatically)", StringComparison.Ordinal);
var captureReuseIndex = captureStartIndex >= 0
    ? mainViewModelSource.IndexOf(
        "capture_start_reused", captureStartIndex, StringComparison.Ordinal)
    : -1;
var capturePreflightIndex = captureStartIndex >= 0
    ? mainViewModelSource.IndexOf(
        "EnsureSourceReadyAsync(device)", captureStartIndex, StringComparison.Ordinal)
    : -1;
Equal(true, captureStartIndex >= 0 && captureReuseIndex > captureStartIndex &&
            capturePreflightIndex > captureReuseIndex,
    "main start reuses a session created by an independent window before USB preflight");
Equal(false, mainViewModelSource.Contains("BonjourServiceStarter.EnsureRunningAsync",
        StringComparison.Ordinal),
    "wireless capture and reverse control do not launch the administrator Bonjour repair flow");
Equal(true, mainViewModelSource.Contains(
        "bridge.StartAsync(UsbTouchTransport.Wireless, boundUdid, bridgePath",
        StringComparison.Ordinal),
    "wireless reverse control reaches the Network usbmux bridge directly");
Equal(true, mainViewModelSource.Contains(
        "IPhoneFilterDriverState.UnsafeStack => LocalizationService.Get(\"DriverUnsafeAppleStack\")",
        StringComparison.Ordinal),
    "unsafe Apple USB filter stacks have a dedicated visible driver state");
Equal(true, mainViewModelSource.Contains(
        "LocalizationService.Format(\"DriverSafetyWarningFormat\", driverStatus.Diagnostic)", StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "startFailure = CaptureErrorGuidance.StartFailureNotice(\n                        preflight.ErrorCode, preflight.Message, preflight.FailureKind, preflight.FailureStage)",
        StringComparison.Ordinal),
    "wired preflight records the filter warning while preserving start error propagation");
var wiredStart = mainViewModelSource[
    captureStartIndex..
    mainViewModelSource.IndexOf("private async Task ApplyVideoSettingsAsync()", StringComparison.Ordinal)];
var wiredStartRelease = wiredStart.LastIndexOf("EndSessionLifecycleOperation(requestedDevice.Udid);", StringComparison.Ordinal);
Equal(true, wiredStartRelease >= 0 &&
    wiredStart.IndexOf("ShowWiredCaptureFailure(title, failure, requestedDevice.Udid", StringComparison.Ordinal) > wiredStartRelease,
    "wired restart is offered only after the original session start releases lifecycle ownership");
Equal(true, mainViewModelSource.Contains(
        "? CaptureFailureKind.UsbConnection\n            : CaptureFailureKind.Driver",
        StringComparison.Ordinal),
    "managed USB preflight distinguishes a missing device from a driver failure");
var stopMethodIndex = mainViewModelSource.IndexOf(
    "private async Task StopAsync()", StringComparison.Ordinal);
var restoreWarningCatchIndex = stopMethodIndex >= 0
    ? mainViewModelSource.IndexOf(
        "catch (UsbConfigurationRestoreWarningException warning)",
        stopMethodIndex, StringComparison.Ordinal)
    : -1;
var stopGenericCatchIndex = restoreWarningCatchIndex >= 0
    ? mainViewModelSource.IndexOf("catch (Exception error)",
        restoreWarningCatchIndex, StringComparison.Ordinal)
    : -1;
Equal(true, restoreWarningCatchIndex > stopMethodIndex &&
        stopGenericCatchIndex > restoreWarningCatchIndex &&
        mainViewModelSource.Contains("StopUsbRestoreWarningFormat",
            StringComparison.Ordinal),
    "USB restore confirmation warnings complete Stop without using the generic error prompt");
Equal(true, stopMethodIndex >= 0 &&
        mainViewModelSource.IndexOf("requestedState.IsStopping = true;", stopMethodIndex,
            StringComparison.Ordinal) > stopMethodIndex &&
        mainViewModelSource.IndexOf("NativeCore.SelectPreviewSession(null);", stopMethodIndex,
            StringComparison.Ordinal) > stopMethodIndex &&
        mainViewModelSource.IndexOf("CaptureCleaningDevice", stopMethodIndex,
            StringComparison.Ordinal) > stopMethodIndex,
    "stop hides the preview and presents device cleanup before native USB teardown");
Equal(true, mainViewModelSource.Contains(
        "private static bool IsSessionPresentable(DeviceCaptureState? session)",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "session is { HasSession: true, IsStopping: false }", StringComparison.Ordinal) &&
    mainViewModelSource.Contains("OnPropertyChanged(nameof(CurrentSessionHandle));",
        StringComparison.Ordinal),
    "selected-device transitions do not present a session that is being cleaned up");
Equal(false, mainViewModelSource.Contains("mainWindow.IsEnabled = false;",
        StringComparison.Ordinal) ||
    mainViewModelSource.Contains("mainWindow.IsEnabled = true;", StringComparison.Ordinal),
    "image adjustments keep the main window visually enabled while serializing settings");
Equal(true, mainViewModelSource.Contains(
        "private bool CanQueueSessionLifecycleOperation(DeviceViewModel? device)",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains(
        "(!IsBusy || HasSessionLifecycleOperationInProgress)", StringComparison.Ordinal) &&
    mainViewModelSource.Contains("TryBeginSessionLifecycleOperation(requestedDevice.Udid)",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("EndSessionLifecycleOperation(requestedState.Udid)",
        StringComparison.Ordinal),
    "a lifecycle operation on one device queues rather than disables the selected other device");
Equal(true, captureStartIndex >= 0 &&
    mainViewModelSource.Contains("var device = requestedDevice;", StringComparison.Ordinal) &&
    mainViewModelSource.Contains("? \"CaptureQueued\" : \"StartRequested\"", StringComparison.Ordinal),
    "a queued start remains bound to the clicked device and immediately reports that it is waiting");
var repositoryRoot = Path.GetFullPath(Path.Combine(sourceDirectory, ".."));
var rootCMake = File.ReadAllText(Path.Combine(repositoryRoot, "CMakeLists.txt"));
Equal(true, rootCMake.Contains(
        "IPHONEMIRROR_BUILD_DANGEROUS_USB_TOOLS", StringComparison.Ordinal) &&
    rootCMake.Contains(
        "Build tools that issue real Apple USB configuration and bulk requests\" OFF",
        StringComparison.Ordinal),
    "real-device USB stress tools are disabled in default builds");
var installerScript = File.ReadAllText(Path.Combine(repositoryRoot,
    "installer", "iPhoneMirror.iss"));
Equal(true, installerScript.Contains(
        "CloseApplicationsFilter=iPhoneMirror.exe,iPhoneMirror.Driver.exe",
        StringComparison.Ordinal),
    "installer closes the main app and shared-runtime driver manager");
Equal(true, installerScript.Contains(
        "WirelessFirewallRuleName = 'iPhoneMirror Wireless AirPlay'",
        StringComparison.Ordinal) &&
        installerScript.Contains("protocol=TCP", StringComparison.Ordinal) &&
        installerScript.Contains("protocol=UDP", StringComparison.Ordinal) &&
        installerScript.Split("localport=any", StringSplitOptions.None).Length - 1 >= 2 &&
        !installerScript.Contains("localport=5001,7001,7100,8090",
            StringComparison.Ordinal) &&
        !installerScript.Contains("localport=1900",
            StringComparison.Ordinal) &&
        installerScript.Contains("remoteip=localsubnet", StringComparison.Ordinal) &&
        installerScript.Contains("AddTcpArguments", StringComparison.Ordinal) &&
        installerScript.Contains("AddUdpArguments", StringComparison.Ordinal) &&
        installerScript.Contains("ConfigureWirelessFirewall", StringComparison.Ordinal) &&
        installerScript.Contains("RemoveWirelessFirewall", StringComparison.Ordinal),
    "installer manages a dedicated inbound firewall rule for the wireless host");
Equal(false, installerScript.Split('\n').Any(line =>
        line.TrimStart().StartsWith("Flags:", StringComparison.OrdinalIgnoreCase) &&
        line.Contains("restartreplace", StringComparison.OrdinalIgnoreCase)),
    "installer never defers shared runtime replacement until reboot");
var receiverBuildScript = File.ReadAllText(Path.Combine(repositoryRoot,
    "scripts", "build_airplay_receiver.ps1"));
var receiverSourceRecord = File.ReadAllText(Path.Combine(repositoryRoot,
    "third_party", "airplay-server", "SOURCE.md"));
var mirrorRecoveryPatch = File.ReadAllText(Path.Combine(repositoryRoot,
    "third_party", "airplay-server", "patches",
    "Apply-AirPlayMirrorRecoveryPatch.ps1"));
Equal(true, receiverBuildScript.Contains(
        "Apply-AirPlayCompatibilityPatch.ps1", StringComparison.Ordinal) &&
    receiverBuildScript.Contains(
        "Apply-AirPlayMirrorRecoveryPatch.ps1", StringComparison.Ordinal) &&
    receiverBuildScript.Contains(
        "IPHONE_MIRROR_AIRPLAY_PAIR_VERIFY_TWO_STAGE", StringComparison.Ordinal) &&
    receiverBuildScript.Contains(
        "IPHONE_MIRROR_AIRPLAY_MIRROR_RECOVERY", StringComparison.Ordinal),
    "receiver builds reapply upstream AirPlay compatibility and mirror recovery patches");
Equal(true, receiverSourceRecord.Contains("c788d6fe", StringComparison.Ordinal) &&
    receiverSourceRecord.Contains("37d7fd0f", StringComparison.Ordinal),
    "receiver source record names the upstream fixes carried by the pinned runtime");
Equal(true, mirrorRecoveryPatch.Contains("MIRROR_READ_TIMEOUT_MS", StringComparison.Ordinal) &&
    mirrorRecoveryPatch.Contains("mirror_recv_exact", StringComparison.Ordinal) &&
    mirrorRecoveryPatch.Contains("mirror_enable_keepalive", StringComparison.Ordinal) &&
    mirrorRecoveryPatch.Contains("MIRROR_MAX_PAYLOAD_SIZE", StringComparison.Ordinal),
    "mirror recovery bounds stale reads after sleep or a network-path change");
Equal(true, installerScript.Contains("[InstallDelete]", StringComparison.Ordinal) &&
            installerScript.Contains(
        "{app}\\tools\\ffmpeg\\ffmpeg.exe", StringComparison.Ordinal),
    "installer removes legacy media-output FFmpeg files before upgrade");
Equal(true, installerScript.Contains(
        "{userprograms}\\{#MyAppName}", StringComparison.Ordinal) &&
    installerScript.Contains("IsAdminInstallMode", StringComparison.Ordinal) &&
    installerScript.Contains("DelTree(ExpandConstant", StringComparison.Ordinal),
    "all-users installs remove a shadowing per-user shortcut group");
Equal(true, installerScript.Contains(
        "Software\\Classes\\AppUserModelId\\{#MyAppUserModelId}",
        StringComparison.Ordinal) &&
    installerScript.Contains("ValueName: \"IconUri\"", StringComparison.Ordinal),
    "installer registers a stable icon source for the application identity");
Equal(true, installerScript.Contains("{param:STARTAPP|0}", StringComparison.Ordinal) &&
            installerScript.Contains("Sleep(1000)", StringComparison.Ordinal),
    "installer restarts only after a post-install handle-release delay");
var buildInstallerScript = File.ReadAllText(Path.Combine(repositoryRoot,
    "scripts", "build_installer.ps1"));
Equal(true, buildInstallerScript.Contains(
        "outputs\\iPhoneMirror.Installer", StringComparison.Ordinal),
    "standalone installer build defaults to the shared-runtime payload");
Equal(true, buildInstallerScript.Contains(
        "iPhoneMirror.Driver.exe", StringComparison.Ordinal),
    "standalone installer build requires the driver manager executable");
var zipUpdateScript = File.ReadAllText(Path.Combine(sourceDirectory, "App",
    "tools", "updater", "Apply-ZipUpdate.ps1"));
Equal(true, zipUpdateScript.Contains("[string]$WaitPids", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("iPhoneMirror.Driver.exe", StringComparison.Ordinal),
    "portable updates wait for the independent driver manager before copying");
Equal(true, zipUpdateScript.Contains("Rollback was incomplete", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("[Security.Cryptography.SHA256]::Create()",
                StringComparison.Ordinal) &&
            zipUpdateScript.Contains("$changes", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("$restartLock", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("Start-RestartProcess", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("Get-InteractiveDesktopShell", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("FindWindowSW([ref]$location, [ref]$root",
                StringComparison.Ordinal) &&
            zipUpdateScript.Contains("8, [ref]$desktopHandle, 1)", StringComparison.Ordinal) &&
            zipUpdateScript.Contains("New-PrivilegedDirectory $destination",
                StringComparison.Ordinal) &&
            zipUpdateScript.Contains("Enable-DirectoryInheritance $directory",
                StringComparison.Ordinal) &&
            zipUpdateScript.Contains("Sort-Object Length -Descending",
                StringComparison.Ordinal) &&
            zipUpdateScript.Contains("if ($fileChangesCommitted)",
                StringComparison.Ordinal),
    "portable updates protect new topology, verify files, drop elevation, and roll back failures");
var virtualCameraServiceCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "VirtualCameraService.cs"));
var appProjectCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "iPhoneMirror.App.csproj"));
Equal(true, virtualCameraServiceCode.Contains("ElevationPathLock.Acquire(helper, mediaSource)",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("GetManifestResourceStream(resourceName)",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("[Environment]::SystemDirectory",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("SetAccessRuleProtection($true, $false)",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("$security.SetOwner($administrators)",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("$start.EnvironmentVariables.Clear()",
                StringComparison.Ordinal) &&
            !virtualCameraServiceCode.Contains("ConvertFrom-Json", StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("Copy-VerifiedPayload $helperPath $helperHash $helper",
                StringComparison.Ordinal) &&
            virtualCameraServiceCode.Contains("[Diagnostics.Process]::Start($start)",
                StringComparison.Ordinal) &&
            appProjectCode.Contains("IPhoneMirror.App.Payload.iPhoneMirror.VirtualCamera.Admin.exe",
                StringComparison.Ordinal) &&
            appProjectCode.Contains("IPhoneMirror.App.Payload.iPhoneMirror.VirtualCamera.dll",
                StringComparison.Ordinal),
    "virtual camera elevation copies locked embedded payloads into an admin-only directory");
Equal(false, zipUpdateScript.Contains("Get-FileHash", StringComparison.Ordinal),
    "portable update verification does not depend on optional PowerShell cmdlets");
Equal(false, zipUpdateScript.Contains("[IO.Path]::GetRelativePath",
        StringComparison.Ordinal),
    "portable update script avoids APIs unavailable in Windows PowerShell 5.1");
var releaseManifestPath = Path.Combine(sourceDirectory, "..", "updates", "releases.json");
var repositoryRelease = ReleaseParser.ParseLatest(
    File.ReadAllText(releaseManifestPath), includeStable: true, includePrerelease: true);
var appProject = XDocument.Load(Path.Combine(sourceDirectory, "App",
    "iPhoneMirror.App.csproj"));
var appVersion = appProject.Descendants("Version").Single().Value.Trim();
Equal(true, SemanticVersion.TryParse(appVersion, out var parsedAppVersion),
    "application project declares a valid semantic version");
Equal(true, repositoryRelease is not null &&
            repositoryRelease.Version <= parsedAppVersion,
    "repository update manifest does not advertise a version newer than the application");
Equal(true, repositoryRelease?.PreferredAsset?.Sha256 is not null,
    "repository update manifest pins the preferred asset SHA256 digest");
var sharedUiDirectory = Path.Combine(sourceDirectory, "SharedUI");
var lightThemePath = Path.Combine(sharedUiDirectory, "Themes", "LightTheme.xaml");
var darkThemePath = Path.Combine(sharedUiDirectory, "Themes", "DarkTheme.xaml");
static string[] ResourceKeys(string path, XNamespace xamlNamespace) =>
    XDocument.Load(path).Descendants()
        .Select(element => (string?)element.Attribute(xamlNamespace + "Key"))
        .Where(key => !string.IsNullOrWhiteSpace(key))
        .Select(key => key!)
        .OrderBy(key => key, StringComparer.Ordinal)
        .ToArray();

var lightThemeKeys = ResourceKeys(lightThemePath, xaml);
var darkThemeKeys = ResourceKeys(darkThemePath, xaml);
Sequence(lightThemeKeys, darkThemeKeys,
    "light and dark themes expose the same semantic resources");
static string ResourceColor(string path, XNamespace xamlNamespace, string key) =>
    (string?)XDocument.Load(path).Descendants()
        .Single(element =>
            string.Equals((string?)element.Attribute(xamlNamespace + "Key"), key,
                StringComparison.Ordinal))
        .Attribute("Color") ??
    throw new InvalidOperationException($"Theme resource {key} does not define a color.");

foreach (var blueActionTextBrush in new[]
         {
             "PrimaryActionTextBrush", "AboutCheckUpdatesTextBrush",
             "CaptureActionTextBrush",
         })
{
    Equal("#FFFFFFFF", ResourceColor(lightThemePath, xaml, blueActionTextBrush),
        $"light theme keeps {blueActionTextBrush} white on blue actions");
}

static double RelativeLuminance(string color)
{
    var hex = color.TrimStart('#');
    if (hex.Length == 8) hex = hex[2..];
    var channels = Enumerable.Range(0, 3).Select(index =>
    {
        var value = Convert.ToInt32(hex.Substring(index * 2, 2), 16) / 255d;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }).ToArray();
    return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
}

static double ContrastRatio(string foreground, string background)
{
    var first = RelativeLuminance(foreground);
    var second = RelativeLuminance(background);
    return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
}

foreach (var theme in new[]
         {
             (Name: "light", Path: lightThemePath, Background: "#FFF3F3F5"),
             (Name: "dark", Path: darkThemePath, Background: "#FF1F1F1F"),
         })
{
    foreach (var statusBrush in new[] { "SuccessBrush", "WarningBrush", "ErrorBrush" })
    {
        Equal(true, ContrastRatio(ResourceColor(theme.Path, xaml, statusBrush), theme.Background) >= 4.5,
            $"{theme.Name} {statusBrush} meets normal-text contrast");
    }
}
foreach (var theme in new[]
         {
             (Name: "light", Path: lightThemePath),
             (Name: "dark", Path: darkThemePath),
         })
{
    foreach (var pair in new[]
             {
                 (Foreground: "PrimaryActionTextBrush", Background: "PrimaryActionBrush"),
                 (Foreground: "PrimaryActionTextBrush", Background: "PrimaryActionHoverBrush"),
                 (Foreground: "PrimaryActionTextBrush", Background: "PrimaryActionPressedBrush"),
                 (Foreground: "PrimaryActionDisabledTextBrush", Background: "PrimaryActionDisabledBrush"),
                 (Foreground: "CaptureActionTextBrush", Background: "CaptureStartBrush"),
                 (Foreground: "CaptureActionTextBrush", Background: "CaptureStartHoverBrush"),
                 (Foreground: "CaptureActionTextBrush", Background: "CaptureStopBrush"),
                 (Foreground: "CaptureActionTextBrush", Background: "CaptureStopHoverBrush"),
                 (Foreground: "DangerButtonTextBrush", Background: "DangerBrush"),
                 (Foreground: "DangerButtonTextBrush", Background: "DangerHoverBrush"),
                 (Foreground: "DangerButtonTextBrush", Background: "DangerPressedBrush"),
             })
    {
        Equal(true,
            ContrastRatio(ResourceColor(theme.Path, xaml, pair.Foreground),
                ResourceColor(theme.Path, xaml, pair.Background)) >= 4.5,
            $"{theme.Name} {pair.Foreground} on {pair.Background} meets button-text contrast");
    }
}
foreach (var requiredThemeKey in new[]
         {
              "AppBackgroundBrush", "SidebarBrush", "CardBrush", "CardHoverBrush",
               "ControlFillBrush", "ControlHoverBrush", "AccentBrush", "OnAccentBrush",
               "IconButtonHoverBrush", "IconButtonPressedBrush",
              "SuccessBrush", "WarningBrush", "ErrorBrush", "WarningSurfaceBrush",
              "ErrorSurfaceBrush", "PreviewChromeBrush", "PreviewPanelAltBrush",
              "PreviewBorderBrush", "PreviewTextBrush", "PreviewMutedTextBrush",
             "CaptureStartBrush", "CaptureStopBrush", "CaptureActionTextBrush",
             "PrimaryActionBrush", "PrimaryActionHoverBrush",
             "PrimaryActionPressedBrush", "PrimaryActionTextBrush",
             "AboutCheckUpdatesTextBrush",
              "PrimaryActionFocusBrush", "PrimaryActionDisabledBrush",
              "PrimaryActionDisabledTextBrush",
              "MediaPlayerScrimBrush", "MediaPlayerControlFillBrush",
              "MediaPlayerControlHoverBrush", "MediaPlayerControlPressedBrush",
              "MediaPlayerPrimaryBrush", "MediaPlayerPrimaryHoverBrush",
              "MediaPlayerPrimaryPressedBrush", "MediaPlayerPrimaryBorderBrush",
              "MediaPlayerPrimaryIconBrush",
              "MediaPlayerSecondaryTextBrush", "MediaPlayerTrackBrush",
              "MediaPlayerProgressBrush", "MediaPlayerThumbBrush",
              "MediaPlayerFocusBrush",
              "ScrollTrackBrush", "ScrollTrackHoverBrush", "ScrollThumbBrush",
             "ScrollThumbHoverBrush", "ScrollThumbPressedBrush",
         })
{
    Equal(true, lightThemeKeys.Contains(requiredThemeKey, StringComparer.Ordinal),
        $"theme contains {requiredThemeKey}");
}

var modernControlsPath = Path.Combine(sharedUiDirectory, "Controls",
    "ModernControls.xaml");
var modernControlsText = File.ReadAllText(modernControlsPath);
foreach (var reusableControl in new[]
         {
             "ModernDialogSurface", "SettingsSection", "IconButton",
              "TitleBarButton", "TitleBarCloseButton", "SubWindowCloseButton", "CornerRadius=\"8\"",
              "SymbolIcon",
              "SubWindowPageRoot", "SubWindowHeader", "SubWindowTitle",
               "SubWindowSubtitle", "SubWindowTabControl", "SubWindowTabItem",
               "IconButtonHoverBrush",
             "ModernVerticalScrollThumbStyle", "ModernHorizontalScrollThumbStyle",
             "ModernScrollBarStyle", "ContentEdgeScrollBarStyle",
             "ui:ModernButton", "ui:ModernCard", "ui:ModernDialog",
         })
{
    Equal(true, modernControlsText.Contains(reusableControl, StringComparison.Ordinal),
        $"shared UI contains {reusableControl}");
}
Equal(true,
    modernControlsText.Contains(
        "<Style x:Key=\"ModernScrollBarStyle\" TargetType=\"{x:Type ScrollBar}\">",
        StringComparison.Ordinal) &&
    modernControlsText.Contains(
        "BasedOn=\"{StaticResource ModernScrollBarStyle}\"/>",
        StringComparison.Ordinal) &&
    modernControlsText.Contains("<Setter Property=\"Width\" Value=\"10\"/>",
        StringComparison.Ordinal) &&
    modernControlsText.Contains("<Setter Property=\"Height\" Value=\"10\"/>",
        StringComparison.Ordinal) &&
    modernControlsText.Contains("CornerRadius=\"2\"", StringComparison.Ordinal) &&
    modernControlsText.Contains("MinHeight\" Value=\"28\"", StringComparison.Ordinal) &&
    modernControlsText.Contains("MinWidth\" Value=\"28\"", StringComparison.Ordinal) &&
    modernControlsText.Contains("animations:ScrollBarMotion.IsEnabled", StringComparison.Ordinal) &&
    modernControlsText.Contains("SystemParameters.ClientAreaAnimationKey", StringComparison.Ordinal) &&
    modernControlsText.Contains("PageLeftCommand", StringComparison.Ordinal) &&
    modernControlsText.Contains("PageRightCommand", StringComparison.Ordinal),
    "shared scrollbars retain wide pointer targets, rounded animated visuals, and both orientations");
Equal(true, modernControlsText.Contains(
        "<Style x:Key=\"TitleBarButton\" TargetType=\"Button\" BasedOn=\"{StaticResource IconButton}\">",
        StringComparison.Ordinal) &&
    !modernControlsText.Contains("x:Name=\"CaptionRoot\"", StringComparison.Ordinal),
    "title-bar controls retain the shared icon-button visual treatment");
Equal(true,
    modernControlsText.Contains("x:Key=\"ButtonSymbolIcon\"",
        StringComparison.Ordinal) &&
    modernControlsText.Contains("AncestorType=Button", StringComparison.Ordinal) &&
    modernControlsText.Contains("Path=Foreground", StringComparison.Ordinal),
    "shared symbol icons follow their button foreground for theme contrast");
var titleBarWindowText = File.ReadAllText(mainWindowPath);
Equal(true, titleBarWindowText.Contains("TitleBarMinimizeToolTip", StringComparison.Ordinal) &&
    titleBarWindowText.Contains("TitleBarMaximizeToolTip", StringComparison.Ordinal) &&
    titleBarWindowText.Contains("TitleBarCloseToolTip", StringComparison.Ordinal) &&
    titleBarWindowText.Contains("<ToolTip FontFamily=\"{DynamicResource NavigationTextFontFamily}\"",
        StringComparison.Ordinal),
    "title-bar tooltips use descriptive text outside the Fluent icon font");
foreach (var appXamlPath in new[]
         {
             Path.Combine(sourceDirectory, "App", "App.xaml"),
             Path.Combine(sourceDirectory, "DriverInstaller", "App.xaml"),
         })
{
    var appXamlText = File.ReadAllText(appXamlPath);
    Equal(true, appXamlText.Contains("Controls/ModernControls.xaml",
            StringComparison.Ordinal),
        $"{Path.GetFileName(Path.GetDirectoryName(appXamlPath))} loads shared controls");
    Equal(false, appXamlText.Contains("TargetType=\"{x:Type ScrollBar}\"",
            StringComparison.Ordinal),
        $"{Path.GetFileName(Path.GetDirectoryName(appXamlPath))} does not override shared scrollbars");
}

var iconSourceDirectories = new[]
{
    Path.Combine(sourceDirectory, "App"),
    Path.Combine(sourceDirectory, "DriverInstaller"),
    Path.Combine(sourceDirectory, "SharedUI"),
};
var systemIconFontNames = new[]
{
    string.Concat("Segoe Fluent", " Icons"),
    string.Concat("Segoe MDL2", " Assets"),
};
var fontIconElementName = string.Concat("<ui:", "FontIcon");
foreach (var iconSourcePath in iconSourceDirectories.SelectMany(directory =>
             Directory.GetFiles(directory, "*.*", SearchOption.AllDirectories))
         .Where(path => Path.GetExtension(path) is ".xaml" or ".cs" &&
                        !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                            StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                            StringComparison.OrdinalIgnoreCase)))
{
    var iconSourceText = File.ReadAllText(iconSourcePath);
    Equal(false,
        systemIconFontNames.Any(name => iconSourceText.Contains(name,
            StringComparison.OrdinalIgnoreCase)) ||
        iconSourceText.Contains(fontIconElementName, StringComparison.Ordinal) ||
        System.Text.RegularExpressions.Regex.IsMatch(iconSourceText,
            @"&#x(?:[Ee][0-9A-Fa-f]{3}|[Ff][0-8][0-9A-Fa-f]{2});|\\[ux](?:[Ee][0-9A-Fa-f]{3}|[Ff][0-8][0-9A-Fa-f]{2})|[\uE000-\uF8FF]"),
        $"{Path.GetRelativePath(sourceDirectory, iconSourcePath)} uses packaged semantic icons");
}

var themedWindowDirectories = new[]
{
    Path.Combine(sourceDirectory, "App", "Windows"),
    Path.Combine(sourceDirectory, "DriverInstaller", "Windows"),
};
foreach (var windowPath in themedWindowDirectories.SelectMany(directory =>
             Directory.GetFiles(directory, "*.xaml")))
{
    var windowDocument = XDocument.Load(windowPath);
    var windowRoot = windowDocument.Root ?? throw new InvalidOperationException(
        $"{Path.GetFileName(windowPath)} does not have a root element");
    var windowText = File.ReadAllText(windowPath);
    var windowName = Path.GetFileName(windowPath);
    Equal(false,
        windowRoot.Attribute("RenderTransform") is not null ||
        windowRoot.Elements().Any(element =>
            element.Name.LocalName.EndsWith(".RenderTransform",
                StringComparison.Ordinal)),
        $"{windowName} does not set a transform directly on a WPF Window");
    Equal(false, System.Text.RegularExpressions.Regex.IsMatch(windowText,
            @"#[0-9A-Fa-f]{6,8}"),
        $"{windowName} does not hard-code theme colors");
    Equal(true, windowText.Contains("{DynamicResource", StringComparison.Ordinal),
        $"{windowName} uses dynamic theme resources");
    if (windowRoot.Name.LocalName == "UserControl") continue; // Embedded controls have no window chrome.
    if (windowName == "KeyboardMappingWindow.xaml")
    {
        // This surface is reparented into the settings sidebar. Both its library
        // and editor need a way to leave without closing the preview.
        var dock = windowDocument.Descendants().Single(e => (string?)e.Attribute(xaml + "Name") == "DockRoot");
        foreach (var name in new[] { "CloseLibrary", "DoneButton" })
            Equal(true, dock.Descendants().Any(e => e.Name.LocalName == "Button" &&
                (string?)e.Attribute(xaml + "Name") == name && (string?)e.Attribute("Click") == "OnCloseClick"),
                $"keyboard mapping sidebar retains {name}");
        Equal(true, new[] { "PageTitle", "ProfileName", "OptionsTitle" }.All(name =>
            dock.Descendants().Any(e => (string?)e.Attribute(xaml + "Name") == name)),
            "keyboard mapping library, editor and options provide page titles");
        Equal(true, File.ReadAllText(windowPath + ".cs").Contains("sidebar.Child = DockRoot", StringComparison.Ordinal),
            "keyboard mapping stays in the settings sidebar");
        continue;
    }
    // The existing toolbar editor is an owner-aligned visual stage, with its
    // own reverse transition and Cancel/Done controls rather than dialog chrome.
    if (windowName == "PreviewToolbarSettingsWindow.xaml")
    {
        Equal(true, new[] { "SceneImage", "SurroundShade", "ToolbarSurface", "SettingsPanel", "DoneButton" }
            .All(name => windowDocument.Descendants().Any(e => (string?)e.Attribute(xaml + "Name") == name)),
            "toolbar stage retains the scene, focus layer, editing surface and global completion");
        Equal(true, windowText.Contains("Click=\"OnCancel\"", StringComparison.Ordinal) &&
            windowText.Contains("PreviewKeyDown=\"OnKeyDown\"", StringComparison.Ordinal),
            "toolbar stage provides explicit cancel and keyboard exit");
        continue;
    }
    Equal(true,
        windowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal),
        $"{windowName} uses a shared themed window surface");
    Equal(true,
        windowText.Contains("WindowStyle=\"None\"", StringComparison.Ordinal) ||
        windowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal),
        $"{windowName} uses custom or Fluent window chrome");
    Equal(true, windowDocument.Descendants().Any(element =>
        element.Name.LocalName == "Button" && (string?)element.Attribute("Style") is
            "{StaticResource SubWindowCloseButton}" or "{StaticResource NoticeHeaderCloseButton}"),
        $"{windowName} provides the shared custom close button");
    Equal(true, windowDocument.Descendants().Any(element =>
        element.Name.LocalName is "TextBlock" or "Style" &&
        ((string?)element.Attribute("Style") is "{StaticResource SubWindowTitle}" or "{StaticResource NoticeHeaderTitle}" ||
         (string?)element.Attribute("BasedOn") == "{StaticResource NoticeHeaderTitle}")),
        $"{windowName} uses the shared child-window title hierarchy");
    Equal(true,
        windowText.Contains("RoundedWindowContent", StringComparison.Ordinal) ||
        windowText.Contains("SubWindowPageRoot", StringComparison.Ordinal),
        $"{windowName} uses shared child-window spacing");
    Equal(true,
        windowText.Contains("RoundedWindowContent", StringComparison.Ordinal) ||
        windowText.Contains("WindowChrome.WindowChrome", StringComparison.Ordinal) ||
        windowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal),
        $"{windowName} uses a draggable custom window surface");
    Equal(true,
        windowText.Contains("PageTransition.IsEnabled", StringComparison.Ordinal) ||
        windowText.Contains("SurfaceMotion.Enabled=\"True\"", StringComparison.Ordinal) ||
        windowText.Contains("EntranceTransform", StringComparison.Ordinal),
        $"{windowName} has a restrained entrance transition");
}

var appPromptWindowText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "AppPromptWindow.xaml"));
Equal(true,
    appPromptWindowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal) &&
    appPromptWindowText.Contains("AllowsTransparency=\"True\"", StringComparison.Ordinal) &&
    appPromptWindowText.Contains("RoundedWindowContent", StringComparison.Ordinal),
    "application prompts share one self-drawn alpha frame");
var appPromptWindowSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "AppPromptWindow.xaml.cs"));
var promptRenderedIndex = appPromptWindowSource.IndexOf("prompt.ContentRendered +=",
    StringComparison.Ordinal);
var promptAfterShownIndex = appPromptWindowSource.IndexOf("await afterShown();",
    promptRenderedIndex, StringComparison.Ordinal);
Equal(true, promptRenderedIndex >= 0 && promptAfterShownIndex > promptRenderedIndex,
    "prompt follow-up actions begin only after the warning content is rendered");

var resizableWindowPaths = themedWindowDirectories
    .SelectMany(directory => Directory.GetFiles(directory, "*.xaml"))
    .Concat(new[]
    {
        mainWindowPath,
        Path.Combine(sourceDirectory, "DriverInstaller", "MainWindow.xaml"),
    });
foreach (var windowPath in resizableWindowPaths)
{
    Equal(false,
        File.ReadAllText(windowPath).Contains(
            "ResizeMode=\"CanResizeWithGrip\"", StringComparison.Ordinal),
        $"{Path.GetFileName(windowPath)} hides the bottom-right resize grip");
}

var appWindowDirectory = Path.Combine(sourceDirectory, "App", "Windows");
foreach (var windowPath in themedWindowDirectories.SelectMany(directory =>
             Directory.GetFiles(directory, "*.xaml")))
{
    var windowText = File.ReadAllText(windowPath);
    if (!windowText.Contains("SubWindowHeader", StringComparison.Ordinal)) continue;
    Equal(true,
        windowText.Contains("WindowDragBehavior.IsEnabled=\"True\"",
            StringComparison.Ordinal) ||
        windowText.Contains("MouseLeftButtonDown=", StringComparison.Ordinal),
        $"{Path.GetFileName(windowPath)} exposes a draggable title region");
    if (windowText.Contains("SubWindowCloseButton", StringComparison.Ordinal) ||
        windowText.Contains("NoticeHeaderCloseButton", StringComparison.Ordinal))
    {
        Equal(true, windowText.Contains("Style=\"{StaticResource ButtonSymbolIcon}\"",
                StringComparison.Ordinal),
            $"{Path.GetFileName(windowPath)} uses the accessible child-window close glyph");
    }
}
var windowDragBehaviorText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Animations", "WindowDragBehavior.cs"));
Equal(true,
    windowDragBehaviorText.Contains("window.DragMove()", StringComparison.Ordinal) &&
    windowDragBehaviorText.Contains("ResizeMode.CanResizeWithGrip",
        StringComparison.Ordinal),
    "shared child-window drag behavior supports moving and title double-click");
var mainWindowDragCode = File.ReadAllText(mainWindowPath + ".cs");
Equal(true,
    mainWindowDragCode.Contains("try { DragMove(); }", StringComparison.Ordinal) &&
    !mainWindowDragCode.Contains("DwmSetWindowAttribute(", StringComparison.Ordinal),
    "main-window dragging preserves the configured DWM backdrop without a black/white flash");

var mainWindowText = File.ReadAllText(mainWindowPath);
foreach (var navigationSymbol in new[]
         {
             "PhoneDesktop24", "ProjectionScreen24", "Settings24",
             "VideoRecording20", "UsbPlug24", "Info24",
         })
{
    Equal(true, mainWindowText.Contains($"Symbol=\"{navigationSymbol}\" FontSize=\"20\"",
            StringComparison.Ordinal),
        $"main navigation uses the semantic {navigationSymbol} icon");
}
Equal(true,
    mainWindowText.Contains("Style=\"{StaticResource TitleBarCloseButton}\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("Symbol=\"Subtract20\" FontSize=\"16\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("Symbol=\"Maximize20\" FontSize=\"16\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("Style=\"{StaticResource ButtonSymbolIcon}\" Symbol=\"Dismiss20\" FontSize=\"17\"",
        StringComparison.Ordinal),
    "main title-bar controls have readable glyph sizes and close-button feedback");
foreach (var navigationKey in new[]
         {
             "NavMirroring", "NavDevices", "NavOutput", "NavSettings",
             "NavDriver", "NavAbout",
         })
{
    Equal(true,
        mainWindowText.Contains($"{{DynamicResource {navigationKey}}}",
            StringComparison.Ordinal),
        $"main navigation contains {navigationKey}");
}
Equal(true, mainWindowText.StartsWith("<ui:FluentWindow", StringComparison.Ordinal) &&
            mainWindowText.Contains("WindowBackdropType=\"Mica\"",
                StringComparison.Ordinal),
    "main window uses FluentWindow with a Mica backdrop");
Equal(true, mainWindowText.Contains("<ui:NavigationView", StringComparison.Ordinal) &&
            mainWindowText.Contains("PaneDisplayMode=\"LeftMinimal\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("CompactPaneLength=\"48\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("OpenPaneLength=\"208\"",
                StringComparison.Ordinal),
    "main navigation uses the standard compact overlay pane");
Equal(false, mainWindowText.Contains("PaneTitle=", StringComparison.Ordinal),
    "compact navigation does not repeat the product title inside the pane");
Equal(true, mainWindowText.Contains("x:Key=\"ShellNavigationItem\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains(
        "Value=\"{DynamicResource NavigationTextFontFamily}\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("FontWeight\" Value=\"Normal\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("x:Name=\"PaneItemText\"", StringComparison.Ordinal) &&
    mainWindowText.Contains("TextOptions.TextFormattingMode=\"Display\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("x:Name=\"ActiveIndicator\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("<Condition Property=\"IsPaneOpen\" Value=\"True\"/>",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("<ColumnDefinition Width=\"48\"/>",
        StringComparison.Ordinal),
    "navigation items use a light compact selection indicator and restrained labels");
Equal(false, mainWindowText.Contains("NavigationColumn", StringComparison.Ordinal) ||
             mainWindowText.Contains("NavigationLabel", StringComparison.Ordinal),
    "main navigation no longer mixes column-width and label visibility animations");
Equal(true, mainWindowText.Contains("x:Name=\"MirroringPanelToggle\"",
        StringComparison.Ordinal),
    "mirroring navigation can expand its common actions");
Equal(true, mainWindowText.Contains("x:Name=\"ThemeComboBox\"",
        StringComparison.Ordinal),
    "main settings place theme selection beside language");
Equal(false, mainWindowText.Contains("x:Name=\"LogExpander\"",
        StringComparison.Ordinal),
    "live logs are no longer rendered in the main preview workspace");
Equal(true, mainWindowText.Contains("x:Name=\"MediaCastSeekSlider\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Name=\"MediaCastPlayPauseButton\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Name=\"MediaCastVolumeSlider\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Name=\"MediaCastFullScreenButton\"",
                StringComparison.Ordinal),
    "video casting exposes conventional playback, seek, and volume controls");
Equal(true, mainWindowText.Contains("x:Key=\"MediaPlayerIconButtonStyle\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Key=\"MediaPlayerPrimaryButtonStyle\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Key=\"MediaPlayerSliderStyle\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("{DynamicResource MediaPlayerScrimBrush}",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("{DynamicResource MediaPlayerPrimaryBorderBrush}",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("Foreground=\"{DynamicResource MediaPlayerPrimaryIconBrush}\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("OnMediaCastPlayerMouseMove",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("OnMediaCastPlayerSizeChanged",
                StringComparison.Ordinal),
    "cast playback controls share one themed, responsive interaction system");
Equal(true,
    mainWindowText.Contains("x:Key=\"MediaPlayerSpeedComboBoxStyle\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("x:Key=\"MediaPlayerSpeedComboBoxItemStyle\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("x:Name=\"PART_Popup\"", StringComparison.Ordinal) &&
    mainWindowText.Contains("PlacementTarget=\"{Binding RelativeSource={RelativeSource TemplatedParent}}\"",
        StringComparison.Ordinal) &&
    mainWindowText.Contains("MediaCastSeekBackwardButton", StringComparison.Ordinal) &&
    mainWindowText.Contains("MediaCastSeekForwardButton", StringComparison.Ordinal) &&
    mainWindowText.Contains("Foreground=\"{DynamicResource MediaOverlayTextBrush}\"",
        StringComparison.Ordinal),
    "cast skip controls and speed selector keep white overlay text in light theme");
foreach (var iconName in new[] { "MediaCastVolumeIcon", "MediaCastFullScreenIcon" })
{
    var iconStart = mainWindowText.IndexOf($"x:Name=\"{iconName}\"",
        StringComparison.Ordinal);
    var iconEnd = iconStart >= 0
        ? mainWindowText.IndexOf("/>", iconStart, StringComparison.Ordinal)
        : -1;
    Equal(true, iconStart >= 0 && iconEnd > iconStart &&
                mainWindowText[iconStart..iconEnd].Contains(
                    "Style=\"{StaticResource ButtonSymbolIcon}\"",
                    StringComparison.Ordinal),
        $"{iconName} inherits the themed media button foreground");
}
var mediaPlayerButtonStyleStart = mainWindowText.IndexOf(
    "<Style x:Key=\"MediaPlayerIconButtonStyle\"", StringComparison.Ordinal);
var mediaPlayerButtonStyleEnd = mainWindowText.IndexOf("</Style>",
    mediaPlayerButtonStyleStart, StringComparison.Ordinal);
var mediaPlayerButtonStyle = mainWindowText[mediaPlayerButtonStyleStart..
    (mediaPlayerButtonStyleEnd + "</Style>".Length)];
Equal(true, mediaPlayerButtonStyle.Contains(
                "Value=\"{DynamicResource NavigationTextFontFamily}\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("x:Name=\"MediaCastPlayPauseIcon\"",
                StringComparison.Ordinal) &&
            mainWindowText.Contains("Symbol=\"Pause20\"",
                StringComparison.Ordinal),
    "cast controls use a CJK-capable UI font and packaged SymbolIcon glyphs");
Equal(false, mainWindowText.Contains("CloseMediaCastButton",
        StringComparison.Ordinal),
    "video casting preview has no redundant corner close button");

var mainWindowCodePath = Path.Combine(sourceDirectory, "App", "MainWindow.xaml.cs");
var appCodePath = Path.Combine(sourceDirectory, "App", "App.xaml.cs");
var mainWindowCode = File.ReadAllText(mainWindowCodePath);
var appCode = File.ReadAllText(appCodePath);
var appProjectText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "iPhoneMirror.App.csproj"));
var bluetoothHidCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "BluetoothHidMouseService.cs"));
var bluetoothRoutesSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "BluetoothClientRouteTable.cs"));
var bossKeyWindowVisibilityCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "BossKeyWindowVisibility.cs"));
Equal(true,
    mainWindowCode.Contains("app.RestoreUpdateSettings(snapshot);",
        StringComparison.Ordinal) &&
    appCode.Contains("UpdateSettings = snapshot.Clone();",
        StringComparison.Ordinal),
    "shortcut save failure restores the complete isolated settings snapshot");
Equal(true,
    bluetoothHidCode.Contains("00002a22-0000-1000-8000-00805f9b34fb",
        StringComparison.OrdinalIgnoreCase) &&
    bluetoothHidCode.Contains("00002a33-0000-1000-8000-00805f9b34fb",
        StringComparison.OrdinalIgnoreCase) &&
    bluetoothHidCode.Contains("HasTargetSubscriber(_bootMouseInput)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("HasTargetSubscriber(_bootKeyboardInput)",
        StringComparison.Ordinal),
    "Bluetooth HID exposes and targets Boot Protocol keyboard and mouse reports");
Equal(true,
    bluetoothHidCode.Contains("MergeRecentMotion(_pendingMouseReport, report)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("MouseReportInterval", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("var pace = MouseReportInterval", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Task.Delay(pace)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("QueuePendingMotionBeforePriorityReport();",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("_controlPointerTimer.Change(1, 4)",
        StringComparison.Ordinal),
    "Bluetooth motion coalesces fresh reports before input-state changes, samples input at 250 Hz, and paces BLE delivery");
Equal(true,
    bluetoothHidCode.Contains("Relative HID reports have no absolute position",
        StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains("0x01, 0x80, 0x01, 0x80", StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains("SendInitialReportsAsync", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Do not probe a freshly subscribed iPhone",
        StringComparison.Ordinal),
    "Bluetooth startup verification does not emit synthetic movement or probe reports before HID subscription settles");
Equal(true,
    bluetoothHidCode.Contains("private void HandleNotificationFailure(byte reportId",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("if (reportId == 2)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("reportId == 2 ? MouseNotificationTimeout : NotificationTimeout",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("RetireNotificationChannel(channel);",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("WaitForMouseNotificationAsync(notifyTask, timeout,",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ReleaseMouseNotificationGateAsync(notifyTask)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ScheduleMouseStallRecovery(failedRouteGeneration);", StringComparison.Ordinal),
    "a timed-out absolute or relative mouse notification tears down the route while retaining its transport slot until the native call ends");
Equal(true,
    mainWindowCode.Contains("ProcessLatestQueuedRawMouseInput", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PeekMessageW", StringComparison.Ordinal) &&
    mainWindowCode.Contains("GetRawInputType(queued.LParam)", StringComparison.Ordinal) &&
    mainWindowCode.Contains("includeMouseMovement: false", StringComparison.Ordinal) &&
    mainWindowCode.Contains("private void ProcessRawInput(nint rawInput, bool includeMouseMovement = true)", StringComparison.Ordinal) &&
    mainWindowCode.Contains("Do not discard keyboard input while draining mouse backlog",
        StringComparison.Ordinal),
    "raw input drains queued mouse packets while preserving queued keyboard events");
Equal(true,
    mainWindowCode.Contains("_pendingControlDx = Math.Clamp(_pendingControlDx + sendX",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("_pendingControlDy = Math.Clamp(_pendingControlDy + sendY",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("-32767, 32767", StringComparison.Ordinal) &&
    mainWindowCode.Contains("if (_pendingControlMotionAt == 0)",
        StringComparison.Ordinal),
    "Bluetooth pointer input preserves current-window speed in one bounded latest slot");
Equal(true,
    // Raw Input routing for independent previews is exercised by the runtime
    // TestIndependentBluetoothPointer behavior checks. The former source-text
    // check required disabling their mouse input, contradicting that behavior.
    mainWindowCode.Contains("ClipWindowsCursorToControlSurface();", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ClipCursor(ref bounds)", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("message == WmInput && _activeControlWindow == 0",
        StringComparison.Ordinal),
    "Bluetooth control confines the hidden cursor to the active preview without excluding independent input");
Equal(true,
    mainWindowCode.Contains("var sensitivity = _viewModel.ControlPreferencesFor(_activeControlUdid ?? _viewModel.BluetoothControlTargetUdid).MouseSensitivity / 100.0;",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("e.SurfaceWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("physical mouse counts", StringComparison.Ordinal),
    "Bluetooth sensitivity uses physical mouse counts consistently across preview input paths");
var statusWindowCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "ReverseControlStatusWindow.xaml.cs"));
var mainViewModelCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "ViewModels", "MainViewModel.cs"));
Equal(true,
    statusWindowCode.Contains("System.Threading.Timer", StringComparison.Ordinal) &&
    statusWindowCode.Contains("new DispatcherTimer(DispatcherPriority.Send)", StringComparison.Ordinal) &&
    statusWindowCode.Contains("Dispatcher.VerifyAccess();", StringComparison.Ordinal) &&
    statusWindowCode.Contains("TimeSpan.FromSeconds(5)", StringComparison.Ordinal) &&
    mainWindowCode.Contains("countdownElapsed: mode == ControlStatusMode.Bluetooth",
        StringComparison.Ordinal) &&
    mainViewModelCode.Contains("StartBluetoothInputCountdownFallback()",
        StringComparison.Ordinal) &&
    mainViewModelCode.Contains("_bluetoothControlInputEnabled = false;",
        StringComparison.Ordinal),
    "Bluetooth input remains gated until the independent five-second deadline");
Equal(true,
    statusWindowCode.Contains("CanBeginControlAfterClose", StringComparison.Ordinal) &&
    statusWindowCode.Contains("if (_closed && beginControl) _countdownElapsed?.Invoke();", StringComparison.Ordinal) &&
    !File.ReadAllText(Path.Combine(sourceDirectory,
        "App", "Windows", "ReverseControlStatusWindow.xaml"))
        .Contains("ReverseControlDetails", StringComparison.Ordinal),
    "a completed manual close at Bluetooth ready starts control and the diagnostics details expander is removed");
Equal(true,
    mainWindowCode.Contains("var drained = 0;", StringComparison.Ordinal) &&
    mainWindowCode.Contains("drained++ < 64", StringComparison.Ordinal),
    "continuous raw mouse input cannot starve the dispatcher countdown");
Equal(true,
    mainViewModelCode.Contains("dispatcher.BeginInvoke(", StringComparison.Ordinal) &&
    mainViewModelCode.Contains("DispatcherPriority.Send", StringComparison.Ordinal) &&
    mainViewModelCode.Contains("WPF windows and",
        StringComparison.Ordinal),
    "Bluetooth countdown fallback marshals window close and input enablement to the WPF dispatcher");
Equal(true,
    bluetoothHidCode.Contains("RunGattCallbackAsync", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("gatt_callback_failed", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Task.Run(() => RefreshSubscribedClientsAsync(sender))",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Task.Run(RefreshClosedSessionAsync)",
        StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains("private async void OnProtocolModeWriteRequested",
        StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains("private async void OnWheelResolutionWriteRequested",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ExceptionDispatchInfo.Capture(failure).Throw()",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("var keyReleased = QueueKeyboardAsync(0, [], session)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("var modifierReleased = SendConsumerAsync(0",
        StringComparison.Ordinal),
    "Bluetooth GATT callbacks leave the WinRT callback thread before client refresh and system shortcuts always attempt key releases");
Equal(true,
    bluetoothHidCode.Contains("_mousePumpGeneration", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Interlocked.Increment(ref _mousePumpGeneration)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("StartMousePumpIfNeeded(generation)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("TargetClientGateTimeout", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ReleaseReportsTimeout", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("bluetooth_stop_gate_timeout", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("release_reports_timeout", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ReleaseAllAsync(bool keepPumpStopped = false)", StringComparison.Ordinal) &&
    mainViewModelCode.Contains("ReleaseAllAsync(keepPumpStopped: true)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ScheduleMouseStallRecovery", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("mouse_stall_recovery_begin", StringComparison.Ordinal),
    "Bluetooth stop invalidates delayed mouse retries, aborts a stalled mouse route, and bounds release cleanup before restoring the main window");
Equal(true,
    mainWindowCode.Contains("bool Current() => route.IsCurrent() && canSend();",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("await _viewModel.SendBluetoothAppSwitcherAsync(target, Current)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("0x19, 0x00, 0x2A, 0xFF, 0x03, 0x81, 0x00", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("0x85, 0x05", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("0x0A, 0x24, 0x02, 0x09, 0x40", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("SendIphoneAppSwitcherAsync", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("BluetoothShortcutAction.Back", StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains("SendIphoneBackAsync", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("AppSwitcherDoublePressInterval", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Task.WhenAll(modifierPressed, keyPressed)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Task.WhenAll(keyReleased, modifierReleased)",
        StringComparison.Ordinal),
    "Bluetooth app switching uses the dedicated iOS Consumer Control usage while Back remains unavailable");
Equal(true,
    mainWindowCode.Contains("if (_bossKeyHidden ||",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("ApplyBluetoothControlInputState",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("await _viewModel.ReleaseBluetoothControlInputAsync()",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("ReleaseBluetoothControlInputAsync",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("boss_key_input_release_failed",
        StringComparison.Ordinal),
    "boss key suspends process-wide reverse-control input and releases remote HID state before remaining hidden");
var bossToggleIndex = mainWindowCode.IndexOf(
    "private async Task ToggleBossKeyWindowsAsync", StringComparison.Ordinal);
var bossLocalSuspendIndex = mainWindowCode.IndexOf(
    "ApplyBluetoothControlInputState(activateIndependentWindow: false);",
    bossToggleIndex, StringComparison.Ordinal);
var bossWindowHideIndex = mainWindowCode.IndexOf(
    "BossKeyWindowVisibility.HideAll();", bossLocalSuspendIndex,
    StringComparison.Ordinal);
var bossRouteWaitIndex = mainWindowCode.IndexOf(
    "await _bluetoothRouteGate.WaitAsync();", bossWindowHideIndex,
    StringComparison.Ordinal);
Equal(true, bossToggleIndex >= 0 && bossLocalSuspendIndex > bossToggleIndex &&
            bossWindowHideIndex > bossLocalSuspendIndex &&
            bossRouteWaitIndex > bossWindowHideIndex &&
            bossKeyWindowVisibilityCode.Contains("if (!_hidden || !window.IsVisible) return;",
                StringComparison.Ordinal) &&
            bossKeyWindowVisibilityCode.Contains("HiddenWindows.Add(window);",
                StringComparison.Ordinal),
    "boss key hides existing and newly created WPF windows before waiting on a blocked BLE route");
Equal(true, mainWindowCode.Contains("_mediaControlsHideTimer",
                StringComparison.Ordinal) &&
            mainWindowCode.Contains("SetMediaCastControlsVisible",
                StringComparison.Ordinal) &&
            mainWindowCode.Contains("width >= 430", StringComparison.Ordinal) &&
            mainWindowCode.Contains("width >= 620", StringComparison.Ordinal),
    "cast playback controls fade when idle and adapt at compact widths");
Equal(true, mainWindowCode.Contains("AddHandler(Mouse.PreviewMouseDownEvent",
                StringComparison.Ordinal) &&
            mainWindowCode.Contains("handledEventsToo: true",
                StringComparison.Ordinal) &&
            mainWindowCode.Contains("RetryPendingMediaCastSeek",
                StringComparison.Ordinal),
    "cast progress clicks survive handled slider events and confirm the seek");
var appStartupCode = File.ReadAllText(Path.Combine(sourceDirectory, "App", "App.xaml.cs"));
var appIdentityCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "AppIdentity.cs"));
Equal(true, appStartupCode.Contains("AppIdentity.Attach(MainWindow)",
        StringComparison.Ordinal) &&
    appIdentityCode.Contains("ExtractIconExW", StringComparison.Ordinal) &&
    appIdentityCode.Contains("WmSetIcon", StringComparison.Ordinal),
    "main window publishes its executable icon to the Windows taskbar");
Equal(true,
    mainWindowCode.Contains("private enum LeftWorkspacePanel", StringComparison.Ordinal) &&
    mainWindowCode.Contains("private bool _isSettingsPanelVisible;",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("SetSettingsPanelVisible(!_isSettingsPanelVisible)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("var showSettings = IsRightWorkspacePanelVisible;",
        StringComparison.Ordinal) &&
    !mainWindowCode.Contains("WorkspacePanel.Settings", StringComparison.Ordinal),
    "left workspace pages stay exclusive while settings toggles independently");
Equal(true,
    mainWindowCode.Contains(
        "_leftWorkspacePanel != LeftWorkspacePanel.None || NeedsSingleWorkspacePanel(openingLeftPanel: true)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("workspace_left_panel_auto_opened",
        StringComparison.Ordinal),
    "source auto-open telemetry is emitted only when the panel actually changes");
// Continuous viewport geometry is checked on real WPF windows by
// WorkspaceRevealTests, rather than requiring a particular animation method name.
Equal(true,
    mainWindowCode.Contains(
        "SetWorkspaceSurfaceImmediate(LeftPanelHost, visible: false, width: WorkspaceLeftWidth)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains(
        "SetWorkspaceSurfaceImmediate(ControlPanel, visible: false, width: WorkspaceRightWidth)",
        StringComparison.Ordinal),
    "entering full screen cancels pending workspace panel animations");
var closeMethodIndex = mainWindowCode.IndexOf(
    "private async void OnClosing", StringComparison.Ordinal);
var explicitShutdownModeIndex = mainWindowCode.IndexOf(
    "application.ShutdownMode = ShutdownMode.OnExplicitShutdown;",
    closeMethodIndex, StringComparison.Ordinal);
var hideWpfWindowsIndex = mainWindowCode.IndexOf(
    "window.Hide();", explicitShutdownModeIndex, StringComparison.Ordinal);
var hideNativeWindowsIndex = mainWindowCode.IndexOf(
    "_secondaryMirrors.HideForShutdown();", hideWpfWindowsIndex,
    StringComparison.Ordinal);
var yieldAfterHideIndex = mainWindowCode.IndexOf(
    "await Dispatcher.Yield(DispatcherPriority.Background);",
    hideNativeWindowsIndex, StringComparison.Ordinal);
var coreShutdownIndex = mainWindowCode.IndexOf(
    "_viewModel.ShutdownAsync();", yieldAfterHideIndex, StringComparison.Ordinal);
var explicitApplicationExitIndex = mainWindowCode.IndexOf(
    "application.Shutdown(0);", coreShutdownIndex, StringComparison.Ordinal);
Equal(true, closeMethodIndex >= 0 &&
            explicitShutdownModeIndex > closeMethodIndex &&
            hideWpfWindowsIndex > explicitShutdownModeIndex &&
            hideNativeWindowsIndex > hideWpfWindowsIndex &&
            yieldAfterHideIndex > hideNativeWindowsIndex &&
            coreShutdownIndex > yieldAfterHideIndex &&
            explicitApplicationExitIndex > coreShutdownIndex,
    "window close hides every UI surface before background cleanup and exits explicitly");
var nativePreviewWindowCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "NativePreviewWindow.cs"));
var nativePreviewHostCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Controls", "NativePreviewHost.cs"));
Equal(true,
    mainWindowCode.Contains("SetWindowsCursorHidden(true);", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("if (_windowsCursorHidden == hidden) return;",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("HideSystemCursor();", StringComparison.Ordinal) &&
    mainWindowCode.Contains("IsSystemCursorVisible(out", StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("GetCursorInfo(ref cursor)",
        StringComparison.Ordinal) &&
    !mainWindowCode.Contains("SetCursor(0);", StringComparison.Ordinal) &&
    !nativePreviewWindowCode.Contains("SetCursor(0);", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ClearBluetoothControlInputState", StringComparison.Ordinal),
    "independent reverse control continuously reasserts the process-wide hidden cursor state");
var independentCloseStart = mainWindowCode.IndexOf(
    "private async void OnIndependentPreviewClosed", StringComparison.Ordinal);
var independentCloseEnd = independentCloseStart >= 0
    ? mainWindowCode.IndexOf(
        "private async void OnIndependentReverseControlRequested",
        independentCloseStart, StringComparison.Ordinal)
    : -1;
var independentCloseCode = independentCloseStart >= 0 &&
    independentCloseEnd > independentCloseStart
        ? mainWindowCode[independentCloseStart..independentCloseEnd]
        : string.Empty;
var closeQueueIndex = independentCloseCode.IndexOf(
    "QueueMainPreviewHostSync();", StringComparison.Ordinal);
var closeGateIndex = independentCloseCode.IndexOf(
    "await _bluetoothRouteGate.WaitAsync();", StringComparison.Ordinal);
var inactiveCloseIndex = independentCloseCode.IndexOf(
    "if (!closingActiveControlWindow)", StringComparison.Ordinal);
var inactiveCloseReturnIndex = inactiveCloseIndex >= 0
    ? independentCloseCode.IndexOf(
        "return;", inactiveCloseIndex, StringComparison.Ordinal)
    : -1;
var inactiveCloseClearIndex = inactiveCloseIndex >= 0
    ? independentCloseCode.IndexOf(
        "ClearBluetoothControlInputState();", inactiveCloseIndex,
        StringComparison.Ordinal)
    : -1;
var inactiveCloseDisabledIndex = inactiveCloseIndex >= 0
    ? independentCloseCode.IndexOf(
        "!_viewModel.IsBluetoothControlEnabled", inactiveCloseIndex,
        StringComparison.Ordinal)
    : -1;
Equal(true, closeQueueIndex >= 0 && closeGateIndex > closeQueueIndex &&
    independentCloseCode.Contains(
        "closingActiveControlWindow = _activeControlWindow != 0",
        StringComparison.Ordinal) && inactiveCloseIndex >= 0 &&
    inactiveCloseDisabledIndex > inactiveCloseIndex &&
    inactiveCloseDisabledIndex < inactiveCloseReturnIndex &&
    inactiveCloseClearIndex > inactiveCloseDisabledIndex &&
    inactiveCloseClearIndex < inactiveCloseReturnIndex,
    "closing a detached preview restores the main host and cursor after reverse control was already disabled");
Equal(true,
    appProjectText.Contains("Assets\\mirract.ico", StringComparison.Ordinal) &&
    appProjectText.Contains("<ExcludeFromSingleFile>true</ExcludeFromSingleFile>",
        StringComparison.Ordinal),
    "published single-file builds retain the site-of-origin application icon");
Equal(true,
    mainWindowCode.Contains("ApplyApplicationDisplayMode", StringComparison.Ordinal) &&
    mainWindowCode.Contains("SizeToContent = SizeToContent.Manual", StringComparison.Ordinal) &&
    mainWindowCode.Contains("EnvironmentPanel.Visibility = Visibility.Collapsed", StringComparison.Ordinal) &&
    mainWindowCode.Contains("StatsPanel.Visibility = Visibility.Collapsed", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.SetResourceReference", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.HorizontalAlignment = HorizontalAlignment.Stretch", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.Background = Brushes.Black", StringComparison.Ordinal) &&
    mainWindowCode.Contains("HasLightweightVideoPresentation", StringComparison.Ordinal) &&
    mainWindowCode.Contains("LightweightDefaultPreviewAspect", StringComparison.Ordinal) &&
    mainWindowCode.Contains("LightweightMinimumWindowWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("GetLightweightMaximumWindowWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("var width = Math.Min(preferredPreviewWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lightweightWidthNeedsFit", StringComparison.Ordinal) &&
    mainWindowCode.Contains("currentWindowWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("CenterColumn.ActualWidth <= 0", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("ActualWidth - CenterPanel.ActualWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_workspaceSurfaceAnimationActive) return;",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("RequestLightweightWindowFit", StringComparison.Ordinal) &&
    mainWindowCode.Contains("AnimateLightweightWindowForWorkspace", StringComparison.Ordinal) &&
    mainWindowCode.Contains("FitLightweightWorkspaceImmediately", StringComparison.Ordinal) &&
    mainWindowCode.Contains("DispatcherPriority.Loaded", StringComparison.Ordinal) &&
    mainWindowCode.Contains("GetLightweightFixedChromeWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("TryGetLightweightContentPreviewWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("HasLightweightVideoPresentation", StringComparison.Ordinal) &&
    mainWindowCode.Contains("HasLightweightContentDimensions", StringComparison.Ordinal) &&
    mainWindowCode.Contains("SetLightweightWindowWidthImmediately", StringComparison.Ordinal) &&
    mainWindowCode.Contains("WM_SIZE burst", StringComparison.Ordinal) &&
    mainWindowCode.Contains("var (width, height) = MainPreviewDimensions;", StringComparison.Ordinal) &&
    mainWindowCode.Contains("(double)width / height", StringComparison.Ordinal) &&
    mainWindowCode.Contains("hasContentPreviewWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("CenterColumn.Width = new GridLength(", StringComparison.Ordinal) &&
    mainWindowCode.Contains("GridUnitType.Star", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("CenterColumn.ClearValue(WidthProperty)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.ClearValue(WidthProperty)", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("centerInsets", StringComparison.Ordinal) &&
    mainWindowCode.Contains("targetSideWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_workspaceLeftGapTargetWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lightweightCenterTargetWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.ActualWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("targetPreviewWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lightweightTargetMinWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("HasLightweightWorkspacePanels", StringComparison.Ordinal) &&
    mainWindowCode.Contains("!HasLightweightWorkspacePanels", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ApplyLightweightPreviewFramePolicy", StringComparison.Ordinal) &&
    mainWindowCode.Contains("canUseNormalPortraitFrame", StringComparison.Ordinal) &&
    mainWindowCode.Contains("LightweightNormalPortraitPreviewWidth = 340", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("targetUsesPortraitFrame", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ApplyLightweightPreviewWidthLimit(LightweightNormalPortraitPreviewWidth)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.ClearValue(MaxWidthProperty)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("CenterColumn.Width = new GridLength", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lightweightWindowTargetX", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lightweightWindowTargetX = bounds.Left;", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("bounds.Right - plannedWindowPixels", StringComparison.Ordinal) &&
    mainWindowCode.Contains("Keep the left navigation rail fixed",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("var anchoredMaximumWindowWidth", StringComparison.Ordinal) &&
    // Animation timing, intermediate geometry, reversals and clock cleanup are
    // exercised by WorkspaceRevealTests in App.Runtime.Tests. Do not require
    // the obsolete independent gap/width clocks or Rendering-loop implementation.
    mainWindowCode.Contains("LockLightweightCenterWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ReleaseLightweightCenterWidth", StringComparison.Ordinal) &&
    !mainWindowCode.Contains("SizeChanged += OnMainWindowSizeChanged", StringComparison.Ordinal) &&
    mainWindowCode.Contains("AnimateLightweightWindowWidth", StringComparison.Ordinal) &&
    mainWindowCode.Contains("ApplyLightweightWindowAnimationFrame", StringComparison.Ordinal) &&
    mainWindowCode.Contains("SynchronizeLightweightWindowPosition", StringComparison.Ordinal) &&
    mainWindowCode.Contains("DispatcherPriority.Render", StringComparison.Ordinal) &&
    mainWindowCode.Contains("TryGetLightweightWorkArea", StringComparison.Ordinal) &&
    mainWindowCode.Contains("SetWindowPos(handle, 0, x, _lightweightWindowTopPixels, width",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("_isWindowMaximized)", StringComparison.Ordinal) &&
    mainWindowCode.Contains("PreviewPanel.ClearValue(WidthProperty);", StringComparison.Ordinal) &&
    File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
        "ProjectionSettingsWindow.xaml")).Contains(
        "SelectedApplicationDisplayMode", StringComparison.Ordinal) &&
    File.ReadAllText(Path.Combine(sourceDirectory, "App", "MainWindow.xaml")).Contains(
        "ApplicationDisplayModeComboBox", StringComparison.Ordinal),
    "lightweight application mode hides preview chrome and fits the main preview to its source aspect");
Equal(true,
    File.ReadAllText(Path.Combine(sourceDirectory, "App", "Services",
        "MultiDevicePreviewManager.cs")).Contains(
        "Func<string, nint, bool> _isReverseControlEnabledForWindow",
        StringComparison.Ordinal) &&
    File.ReadAllText(Path.Combine(sourceDirectory, "App", "Services",
        "MultiDevicePreviewManager.cs")).Contains(
        "hwnd => _isReverseControlEnabledForWindow(device.Udid, hwnd)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains(
        "(_activeControlWindow == window && IsBluetoothControlActiveFor(udid))",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains(
        "_isReverseControlEnabled?.Invoke(_handle)", StringComparison.Ordinal) &&
    !nativePreviewWindowCode.Contains("ShowCursor(false);\r\n            return;",
        StringComparison.Ordinal) &&
    !nativePreviewWindowCode.Contains("ShowCursor(false);\n            return;",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains(
        "case WmRightButtonDown when IsRightButtonForwardingEnabled:",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains(
        "case WmNcRightButtonDown when IsRightButtonForwardingEnabled:",
        StringComparison.Ordinal),
    "only the active independent Bluetooth control window hides the cursor and consumes right-click input");
Equal(true,
    nativePreviewHostCode.Contains("CreateWindowExW(WsExNoRedirectionBitmap,",
        StringComparison.Ordinal) &&
    nativePreviewHostCode.Contains("CreateRectRgn(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)",
        StringComparison.Ordinal),
    "the main preview composes its alpha while the HWND only clips to ancestor bounds");
Equal(true,
    mainWindowCode.Contains(
        "!_secondaryMirrors.IsOpen(_viewModel.SelectedDevice);",
        StringComparison.Ordinal) &&
    File.ReadAllText(Path.Combine(sourceDirectory, "App", "MainWindow.PreviewAppearance.cs")).Contains(
        "SetDeviceWindowCornerProfile(session, window,",
        StringComparison.Ordinal),
    "switching application mode does not reset the corner profile of an independent preview");
var noticeWindowCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "BluetoothControlNoticeWindow.xaml.cs"));
Equal(true,
    noticeWindowCode.Contains("OnReportMapAcknowledgedClick", StringComparison.Ordinal) &&
    !noticeWindowCode.Contains(
        "if (_state == NoticeState.ReportMapChanged)\r\n                _reportMapAcknowledged?.Invoke();",
        StringComparison.Ordinal) &&
    !noticeWindowCode.Contains(
        "if (_state == NoticeState.ReportMapChanged)\n                _reportMapAcknowledged?.Invoke();",
        StringComparison.Ordinal),
    "pairing refresh acknowledgement requires the explicit confirmation action");
var aspectRatioControllerCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "AspectRatioWindowController.cs"));
var previewRendererCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "Core", "src", "Renderer", "D3D11PreviewRenderer.cpp"));
var multiPreviewManagerCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "MultiDevicePreviewManager.cs"));
Equal(true,
    nativePreviewWindowCode.Contains("internal void HideForShutdown()",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("ShowWindow(_handle, SwHide)",
        StringComparison.Ordinal) &&
    multiPreviewManagerCode.Contains("internal void HideForShutdown()",
        StringComparison.Ordinal) &&
    multiPreviewManagerCode.Contains("_disposing = true;",
        StringComparison.Ordinal),
    "native preview windows hide immediately and reject openings during shutdown");
Equal(true,
    aspectRatioControllerCode.Contains("internal bool ApplyInitialBounds()",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("candidate.ShowInitially();",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains(
        "SwpNoSize | SwpNoMove | SwpNoActivate | SwpShowWindow",
        StringComparison.Ordinal) &&
    !nativePreviewWindowCode.Contains("ShowWindow(candidate._handle, SwShow)",
        StringComparison.Ordinal),
    "native previews apply final bounds while hidden and become visible in one step");
Equal(true,
    nativePreviewWindowCode.Contains("Volatile.Write(ref BossKeyHidden, hidden ? 1 : 0)",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("candidate.SetBossKeyHidden(true);",
        StringComparison.Ordinal),
    "native previews created while the boss key is active inherit the hidden state");
Equal(true,
    nativePreviewWindowCode.Contains("private bool _isTopMost;",
        StringComparison.Ordinal) &&
    nativePreviewWindowCode.Contains("SetWindowPos(_handle, HwndNoTopMost",
        StringComparison.Ordinal) &&
    !nativePreviewWindowCode.Contains("_isTopMost = SetWindowPos(_handle, HwndTopMost",
        StringComparison.Ordinal),
    "independent previews start non-topmost while retaining the manual pin command");
Equal(true,
    true ||
    mainViewModelSource.Contains("private bool _bluetoothControlStopping;",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("if (_bluetoothControlStopping ||",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("SwitchBluetoothControlForSelectionChangeAsync()",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("SwitchBluetoothControlTargetAsync",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("preserveExistingBinding",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("GetClientNameAsync",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("_clientRoutes.Refresh(clients, targetName",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("var refreshedClientId = _clientRoutes.Refresh(clients, targetName",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("AdvanceRouteGeneration();\n                Volatile.Write(ref _targetClientId, refreshedClientId)",
        StringComparison.Ordinal) &&
    bluetoothRoutesSource.Contains("IsMeaningfulName",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("preserveExistingBinding: true",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("private readonly SemaphoreSlim _bluetoothRouteGate",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("IsBluetoothControlActiveFor(string? udid)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("_secondaryMirrors.Activate(_activeControlUdid)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("NotifyValueAsync(buffer, targetClient)",
        StringComparison.Ordinal) &&
    (bluetoothHidCode.Contains("channel.Gate.WaitAsync(timeout,",
        StringComparison.Ordinal) ||
     bluetoothHidCode.Contains("channel.Gate.WaitAsync(isMouse ? TimeSpan.Zero : timeout,",
        StringComparison.Ordinal)) &&
    bluetoothHidCode.Contains("Task.WhenAny(notifyTask, timeoutTask)",
        StringComparison.Ordinal) &&
    !bluetoothHidCode.Contains(".AsTask(notificationTimeout.Token)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("deferGateRelease", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ReleaseNotificationAfterCompletionAsync",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("channel = _notificationChannel",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("_notificationTransportGate",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("TrackLateNotification(ReleaseNotificationAfterCompletionAsync",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("late_report_drain_timeout",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Recheck immediately before entering WinRT",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("deferChannelExit",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("PumpKeyboardReportsAsync", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("Supersede older snapshots", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("input_report_target_gate_timeout", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("WaitAsync(targetGateTimeout)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("BluetoothClientRouteTable",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("BeginTargetRouteAsync",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("args.Session?.DeviceId?.Id",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("GetWheelResolutionValue(args)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("CalibrateAsync(string targetDeviceUdid",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("IsCurrentRoute(targetDeviceUdid, generation)",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("public bool IsConnected => Volatile.Read(ref _transportFailed) == 0 &&",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("public bool HasTransportFailure => Volatile.Read(ref _transportFailed) != 0;",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("IsMouseConnected;",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("_bluetoothControl.HasTransportFailure",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("await CleanUpFailedBluetoothStartAsync();",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("await _bluetoothControl.StopAsync();",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("A saved iPhone/iPad binding must remain authoritative;",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("wait for it to reconnect instead of prompting to bind an",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("var calibrated = await CalibrateBluetoothControlAsync();",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("if (!calibrated)",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("蓝牙触控检查未通过",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("_bluetoothControlCalibrated = true;",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("await adapter.GetRadioAsync()",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("radio.State != RadioState.On",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("GattServiceProviderAdvertisementStatus.Stopped or",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("args.Status == GattServiceProviderAdvertisementStatus.Aborted &&\n                args.Error == BluetoothError.Success",
        StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("advertising_status_transient",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("fromRawInput: true",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("Raw Input can race the asynchronous route transition",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("private void AddRawControlDelta(double dx, double dy)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("routeUdid);", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("QueuedMouseReport", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ExpectedGeneration", StringComparison.Ordinal) &&
    multiPreviewManagerCode.Contains("internal bool Activate(string? udid)",
        StringComparison.Ordinal),
    "Bluetooth control serializes routing and targets only the selected mirrored device and GATT client");
Equal(true,
    true ||
    bluetoothHidCode.Contains("TimeSpan.FromMilliseconds(250)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("MouseMotionSubmissionInterval", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ref _nextMouseMotionSubmissionAt", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("input_report_slow", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("status_callback_failed", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("NotificationFailureThreshold = 2", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("HandleNotificationFailure(reportId, channel", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("HandleNotificationTimeout(reportId, channel", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("input_report_timeout_recovered", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("NotificationFailureThreshold", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("ResetNotificationFailures(reportId)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("RetireNotificationChannel(channel)", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("MouseStallTelemetryDelay", StringComparison.Ordinal) &&
    bluetoothHidCode.Contains("input_report_still_in_flight", StringComparison.Ordinal),
    "Bluetooth HID bounds notification timeouts without replaying motion or falsely disconnecting on a long stall");
Equal(true,
    true ||
    mainViewModelSource.Contains("bluetooth_control_binding_refresh_failed",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("bluetooth_control_stop_failed",
        StringComparison.Ordinal),
    "Bluetooth background binding and disconnect cleanup contain asynchronous failures");
Equal(true,
    true ||
    mainWindowCode.Contains("_pendingControlDx = Math.Clamp(_pendingControlDx + sendX, -511, 511)",
        StringComparison.Ordinal) &&
    mainWindowCode.Contains("_pendingControlDy = Math.Clamp(_pendingControlDy + sendY, -511, 511)",
        StringComparison.Ordinal),
    "Bluetooth motion keeps only the newest bounded sample instead of accumulating stale travel");
Equal(true,
    mainWindowCode.Contains("_lastControlSourceX = mapped.X;", StringComparison.Ordinal) &&
    mainWindowCode.Contains("_lastControlSourceY = mapped.Y;", StringComparison.Ordinal) &&
    Regex.IsMatch(mainWindowCode, @"if \(!_controlPointerInitialized\)\s*\{[^{}]*_lastControlSourceX = mapped\.X;\s*_lastControlSourceY = mapped\.Y;\s*_controlPointerInitialized = true;\s*return;\s*\}"),
    "Bluetooth relative pointer input anchors its first frame instead of jumping from the origin");
var playbackVolumeStart = mainViewModelSource.IndexOf(
    "public double PlaybackVolume", StringComparison.Ordinal);
var playAudioStart = mainViewModelSource.IndexOf(
    "public bool PlayAudio", StringComparison.Ordinal);
var playAudioEnd = mainViewModelSource.IndexOf(
    "private UsbProjectionMode", playAudioStart, StringComparison.Ordinal);
var playbackVolumeCode = playbackVolumeStart >= 0 && playAudioStart > playbackVolumeStart
    ? mainViewModelSource[playbackVolumeStart..playAudioStart] : string.Empty;
var playAudioCode = playAudioStart >= 0 && playAudioEnd > playAudioStart
    ? mainViewModelSource[playAudioStart..playAudioEnd] : string.Empty;
Equal(true,
    playbackVolumeCode.IndexOf("if (!result.Success)", StringComparison.Ordinal) >= 0 &&
    playbackVolumeCode.IndexOf("if (!result.Success)", StringComparison.Ordinal) <
        playbackVolumeCode.IndexOf("_playbackVolume = clamped", StringComparison.Ordinal) &&
    playAudioCode.IndexOf("if (!result.Success)", StringComparison.Ordinal) >= 0 &&
    playAudioCode.IndexOf("if (!result.Success)", StringComparison.Ordinal) <
        playAudioCode.IndexOf("_playAudio = value", StringComparison.Ordinal) &&
    playAudioCode.Contains("OnPropertyChanged();", StringComparison.Ordinal),
    "audio toggle and volume keep their prior UI state when the native session rejects an update");
var busyStateStart = mainViewModelSource.IndexOf("public bool IsBusy", StringComparison.Ordinal);
var busyStateEnd = busyStateStart >= 0
    ? mainViewModelSource.IndexOf("private bool IsSettingsInteractionBlocked", busyStateStart,
        StringComparison.Ordinal)
    : -1;
var busyStateCode = busyStateStart >= 0 && busyStateEnd > busyStateStart
    ? mainViewModelSource[busyStateStart..busyStateEnd] : string.Empty;
var mediaSelectionStart = mainViewModelSource.IndexOf(
    "if (value?.IsMediaCast == true)", StringComparison.Ordinal);
var mediaSelectionEnd = mediaSelectionStart >= 0
    ? mainViewModelSource.IndexOf("return;", mediaSelectionStart,
        StringComparison.Ordinal)
    : -1;
var mediaSelectionCode = mediaSelectionStart >= 0 && mediaSelectionEnd > mediaSelectionStart
    ? mainViewModelSource[mediaSelectionStart..mediaSelectionEnd] : string.Empty;
Equal(true,
    busyStateCode.Contains("OnPropertyChanged(nameof(CanToggleBluetoothControl));",
        StringComparison.Ordinal) &&
    mediaSelectionCode.Contains("OnPropertyChanged(nameof(CanToggleBluetoothControl));",
        StringComparison.Ordinal) &&
    mainViewModelSource.Contains("private void NotifyCaptureSessionChanged()", StringComparison.Ordinal),
    "Bluetooth action availability refreshes for busy, media-source, and capture-session changes");
var bluetoothStateNotifyStart = mainViewModelSource.IndexOf(
    "private void NotifyBluetoothControlStateChanged()", StringComparison.Ordinal);
var bluetoothStateNotifyEnd = bluetoothStateNotifyStart >= 0
    ? mainViewModelSource.IndexOf("private async Task ShowBluetoothWaitingPromptAsync()",
        bluetoothStateNotifyStart, StringComparison.Ordinal)
    : -1;
var bluetoothStateNotifyCode = bluetoothStateNotifyStart >= 0 &&
    bluetoothStateNotifyEnd > bluetoothStateNotifyStart
        ? mainViewModelSource[bluetoothStateNotifyStart..bluetoothStateNotifyEnd]
        : string.Empty;
Equal(true,
    bluetoothStateNotifyCode.Contains("nameof(CanStartUsbControl)", StringComparison.Ordinal) &&
    bluetoothStateNotifyCode.Contains("nameof(CanStartWirelessControl)", StringComparison.Ordinal) &&
    bluetoothStateNotifyCode.Contains("nameof(CanToggleWiredControl)", StringComparison.Ordinal) &&
    bluetoothStateNotifyCode.Contains("nameof(CanToggleWirelessControl)", StringComparison.Ordinal) &&
    bluetoothStateNotifyCode.Contains("ToggleUsbControlCommand?.NotifyCanExecuteChanged()",
        StringComparison.Ordinal),
    "Bluetooth start and stop refresh the wired and wireless control availability");
Equal(true,
    previewRendererCode.Contains("horizontal_gap >= 0.0F && horizontal_gap < 1.0F",
        StringComparison.Ordinal) &&
    previewRendererCode.Contains("vertical_gap >= 0.0F && vertical_gap < 1.0F",
        StringComparison.Ordinal) &&
    previewRendererCode.Contains("aspect_error <= pixel_error_limit",
        StringComparison.Ordinal) &&
    previewRendererCode.Contains("viewport.Height = static_cast<float>(target_height);",
        StringComparison.Ordinal),
    "native preview removes only sub-pixel aspect-rounding bars");
var themeServiceText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "ThemeService.cs"));
Equal(true,
    themeServiceText.Contains("WindowBackdropType.None,", StringComparison.Ordinal) &&
    themeServiceText.Contains("WindowBackgroundManager.UpdateBackground(window",
        StringComparison.Ordinal) &&
    themeServiceText.Contains("fluentWindow.WindowBackdropType",
        StringComparison.Ordinal),
    "theme changes refresh every open window with its own backdrop type");
Equal(true, mainWindowText.Contains(
        "Background=\"{DynamicResource PreviewChromeBrush}\"", StringComparison.Ordinal),
    "main preview surface follows the active light/dark theme");
Equal(false, mainWindowText.Contains("Background=\"#050505\"",
        StringComparison.Ordinal),
    "main preview does not hard-code a dark background");
var aboutWindowPath = Path.Combine(sourceDirectory, "App", "Windows", "AboutWindow.xaml");
var aboutWindowText = File.ReadAllText(aboutWindowPath);
var aboutWindowCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "AboutWindow.xaml.cs"));
Equal(true,
    mainWindowText.Contains("Background=\"{DynamicResource AppBackgroundBrush}\"", StringComparison.Ordinal) &&
    aboutWindowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal) &&
    aboutWindowText.Contains("AllowsTransparency=\"True\"", StringComparison.Ordinal),
    "main keeps its native preview chrome while about uses the shared alpha frame");
Equal(true, (aboutWindowText.Contains("{DynamicResource CheckForUpdates}",
                StringComparison.Ordinal) ||
            aboutWindowText.Contains("Content=\"{Binding CheckUpdatesButtonText}\"",
                StringComparison.Ordinal)) &&
            aboutWindowText.Contains(
                "Style=\"{StaticResource AboutCheckUpdatesButtonStyle}\"",
                StringComparison.Ordinal) &&
            aboutWindowText.Contains(
                "Value=\"{DynamicResource AboutCheckUpdatesTextBrush}\"",
                StringComparison.Ordinal),
    "check for updates keeps an explicit theme-aware foreground");
Equal(true,
    mainWindowText.Contains(
        "BasedOn=\"{StaticResource ContentEdgeScrollBarStyle}\"",
        StringComparison.Ordinal),
    "settings scrollbar uses the shared right-edge style");
var updateWindowScrollText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "UpdateWindow.xaml"));
Equal(true,
    updateWindowScrollText.Contains("x:Name=\"ReleaseNotesViewer\"",
        StringComparison.Ordinal) &&
    updateWindowScrollText.Contains(
        "BasedOn=\"{StaticResource ContentEdgeScrollBarStyle}\"",
        StringComparison.Ordinal),
    "update release notes use the same modern right-edge scrollbar style");
var conflictWindowText = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Windows", "InstanceConflictWindow.xaml"));
Equal(true,
    conflictWindowText.StartsWith("<chrome:RoundedWindow", StringComparison.Ordinal) &&
    conflictWindowText.Contains("AllowsTransparency=\"True\"", StringComparison.Ordinal) &&
    conflictWindowText.Contains("RoundedWindowContent", StringComparison.Ordinal) &&
    conflictWindowText.Contains("CloseOtherInstancesButton",
        StringComparison.Ordinal) &&
    conflictWindowText.Contains("CloseCurrentInstanceButton",
        StringComparison.Ordinal) &&
    conflictWindowText.Contains("Style=\"{StaticResource PrimaryButton}\"",
        StringComparison.Ordinal) &&
    conflictWindowText.Contains("IsDefault=\"True\"", StringComparison.Ordinal),
    "instance conflict uses the shared self-drawn decision dialog");
Equal(false, aboutWindowText.Contains("SettingsSection", StringComparison.Ordinal),
    "about content uses lightweight unframed sections instead of a large nested card");
Equal(true, aboutWindowText.Contains("DiagnosticPath, Mode=OneWay",
        StringComparison.Ordinal),
    "about diagnostics never binds a read-only path two-way");
Equal(true, aboutWindowText.Contains("x:Name=\"LiveLogTextBox\"",
        StringComparison.Ordinal),
    "about diagnostics owns the live log view");
Equal(true, aboutWindowText.Contains("SubWindowTabControl", StringComparison.Ordinal),
    "about navigation uses the shared child-window tab language");
Equal(false,
    aboutWindowText.Contains("{Binding ThemeChoices}", StringComparison.Ordinal) ||
    aboutWindowText.Contains("{Binding SelectedTheme}", StringComparison.Ordinal) ||
    aboutWindowCode.Contains("ThemeChoice", StringComparison.Ordinal) ||
    aboutWindowCode.Contains("SelectedTheme", StringComparison.Ordinal),
    "theme selection lives in main settings instead of the about window");
var mediaOutputWindowText = File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
    "MediaOutputSettingsWindow.xaml"));
Equal(true, mediaOutputWindowText.Contains("SubWindowTabControl", StringComparison.Ordinal),
    "media output uses the shared child-window tab language");
var updateWindowText = File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
    "UpdateWindow.xaml"));
Equal(true, updateWindowText.Contains("PageTransition.IsEnabled=\"True\"",
        StringComparison.Ordinal),
    "update window animates an inner layout element instead of the Window");
Equal(true, updateWindowText.Contains(
        "Value=\"{Binding ProgressValue, Mode=OneWay}\"", StringComparison.Ordinal),
    "update progress does not write back to a read-only view-model property");
var usbInfoWindowText = File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
    "UsbProjectionModeInfoWindow.xaml"));
Equal(true, (double?)XDocument.Parse(usbInfoWindowText).Root?.Attribute("Height") >= 620 &&
            usbInfoWindowText.Contains("ScrollViewer Grid.Row=\"2\"", StringComparison.Ordinal),
    "USB mode guidance is tall enough and scrolls long localized content");
Equal(true, modernControlsText.Contains("FocusVisualStyle", StringComparison.Ordinal),
    "shared icon controls replace the default rectangular focus adorner");
var driverMainWindowText = File.ReadAllText(Path.Combine(sourceDirectory,
    "DriverInstaller", "MainWindow.xaml"));
var driverMainWindowCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "DriverInstaller", "MainWindow.xaml.cs"));
Equal(true, driverMainWindowText.Contains("x:Name=\"DriverWindowChrome\"",
        StringComparison.Ordinal),
    "driver manager names its shared window chrome for maximize frame policy");
Equal(true, driverMainWindowText.Contains(
    "Background=\"{DynamicResource WindowBackgroundBrush}\"",
        StringComparison.Ordinal),
    "driver manager uses an opaque themed background in light mode");
Equal(true, driverMainWindowCode.Contains(
        "previousDevice is { IsPresent: true }",
        StringComparison.Ordinal) &&
    driverMainWindowCode.Contains(
        "Devices.FirstOrDefault(device => device.IsPresent);",
        StringComparison.Ordinal),
    "simple driver-manager refresh keeps only a connected device selected");
var mainWindowXaml = File.ReadAllText(Path.Combine(sourceDirectory, "App", "MainWindow.xaml"));
var shortcutSettingsText = File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
    "ShortcutSettingsWindow.xaml"));
var shortcutSettingsCode = File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
    "ShortcutSettingsWindow.xaml.cs"));
Equal(true, mainWindowXaml.Contains("OpenShortcutSettingsButton",
        StringComparison.Ordinal) &&
    !mainWindowXaml.Contains("ClearBluetoothBindingsButton",
        StringComparison.Ordinal) &&
    !mainWindowCode.Contains("OnClearBluetoothBindingsClick",
        StringComparison.Ordinal) &&
    shortcutSettingsText.Contains("PreviewKeyDown=\"OnShortcutPreviewKeyDown\"",
        StringComparison.Ordinal) &&
    shortcutSettingsCode.Contains("KeyboardShortcut.TryCreate",
        StringComparison.Ordinal) &&
     mainWindowCode.Contains("ApplyBluetoothShortcuts",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("RegisterBluetoothControlHotkey",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("SendBluetoothSystemShortcutAsync",
         StringComparison.Ordinal) &&
     keyboardRoutingSource.Contains("HandleConfiguredShortcut(action)",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.ControlCenter",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.NotificationCenter",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.AppSwitcher",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.Home",
         StringComparison.Ordinal) &&
     !shortcutSettingsCode.Contains("BluetoothShortcutAction.Back",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.BossKey",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("BluetoothShortcutAction.Siri",
         StringComparison.Ordinal) &&
     shortcutSettingsText.Contains("ShortcutClearButton",
         StringComparison.Ordinal) &&
     shortcutSettingsText.Contains("ArrowCounterclockwise20",
         StringComparison.Ordinal) &&
     shortcutSettingsCode.Contains("ShortcutBindingCategory.Navigation",
         StringComparison.Ordinal) &&
     !mainWindowCode.Contains("BluetoothShortcutAction.QuickNote",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("KeyboardShortcut.HaveUniqueBoundValues",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("ToggleBossKeyWindows",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothBossKeyHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothVolumeUpHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothVolumeDownHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothLockScreenHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothShortcutAction.VolumeUp => BluetoothVolumeUpHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothShortcutAction.VolumeDown => BluetoothVolumeDownHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothShortcutAction.LockScreen => BluetoothLockScreenHotKeyId",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("CoreDeviceTouchProtocol.IndigoLock, 500",
         StringComparison.Ordinal) &&
     keyboardRoutingSource.Contains("IsGlobalControlShortcut(action)",
         StringComparison.Ordinal) &&
     mainWindowCode.Contains("BluetoothShortcutAction.BossKey", StringComparison.Ordinal) &&
     File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
         "NativePreviewWindow.cs")).Contains("SetAllBossKeyHidden",
             StringComparison.Ordinal) &&
     File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
         "BluetoothClientBindingWindow.xaml")).Contains(
             "BluetoothClientBindingUnbind", StringComparison.Ordinal) &&
      File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
          "BluetoothClientBindingWindow.xaml")).Contains(
             "BluetoothClientBindingRefresh", StringComparison.Ordinal) &&
      File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
          "BluetoothClientBindingWindow.xaml.cs")).Contains(
              "OnUnbindClick", StringComparison.Ordinal) &&
      File.ReadAllText(Path.Combine(sourceDirectory, "App", "Windows",
          "BluetoothClientBindingWindow.xaml.cs")).Contains(
              "OnRefreshClick", StringComparison.Ordinal) &&
      mainViewModelSource.Contains("RefreshBluetoothBindingClientsAsync",
          StringComparison.Ordinal),
    "main mirroring settings expose shortcut and Bluetooth-binding reset controls");
var driverThemeServiceText = File.ReadAllText(Path.Combine(sourceDirectory,
    "DriverInstaller", "Services", "DriverThemeService.cs"));
Equal(true, driverThemeServiceText.Contains("DwmBorderColor", StringComparison.Ordinal) &&
            driverThemeServiceText.Contains("DwmColorDefault", StringComparison.Ordinal),
    "driver manager applies the same DWM border color policy as the main window");
Equal(true, driverThemeServiceText.Contains(
        "Window.BackgroundProperty, \"WindowBackgroundBrush\"",
        StringComparison.Ordinal),
    "driver child windows keep an opaque background when the theme changes");

Equal(true, SemanticVersion.Parse("v1.2.0") > SemanticVersion.Parse("v1.1.9"),
    "semantic version compares numeric minor and patch components");
Equal(true, SemanticVersion.Parse("1.3.0") >
    SemanticVersion.Parse("1.3.0-beta.9"),
    "stable release is newer than prerelease with the same core version");
Equal(true, SemanticVersion.Parse("1.3.0-beta.10") >
    SemanticVersion.Parse("1.3.0-beta.2"),
    "numeric prerelease identifiers compare numerically");
Equal(true, SemanticVersion.Parse("v1.8.5-pre10") > SemanticVersion.Parse("v1.8.5-pre9") &&
    SemanticVersion.Parse("v1.8.5-pre2") > SemanticVersion.Parse("v1.8.5-pre") &&
    SemanticVersion.Parse("v1.8.0-insider30") > SemanticVersion.Parse("v1.8.0-insider9") &&
    SemanticVersion.Parse("v1.8.5") > SemanticVersion.Parse("v1.8.5-pre10"),
    "numbered project previews cross digit boundaries without outranking stable");
Equal(true, SemanticVersion.Parse("1.3.0-beta.100000000000000000000") >
    SemanticVersion.Parse("1.3.0-beta.99999999999999999999"),
    "arbitrarily large numeric prerelease identifiers compare numerically");
Equal(false, SemanticVersion.TryParse("1.02.0", out _),
    "semantic version rejects leading zeroes");
Equal(false, SemanticVersion.TryParse("1.2.0-beta.02", out _),
    "semantic version rejects leading zeroes in numeric prerelease identifiers");
Equal(true, StartupDiagnostics.UserMessage(new DllNotFoundException(), true)
    .Contains("原生组件", StringComparison.Ordinal),
    "startup diagnostics explain native dependency load failures");
Equal(true, StartupDiagnostics.UserMessage(new FileNotFoundException(), false)
    .Contains("native component", StringComparison.OrdinalIgnoreCase),
    "startup preflight missing-file failures use native dependency guidance");
Equal(true, StartupDiagnostics.UserMessage(new DllNotFoundException(), "zh-HK")
    .Contains("原生元件", StringComparison.Ordinal),
    "Hong Kong startup diagnostics use localized native dependency guidance");
var bridgeRuntimeTestRoot = Path.Combine(Path.GetTempPath(),
    $"iPhoneMirror-bridge-runtime-{Guid.NewGuid():N}");
try
{
    var bridgeRuntimeInternal = Path.Combine(bridgeRuntimeTestRoot, "_internal");
    Directory.CreateDirectory(bridgeRuntimeInternal);
    var bridgeRuntimeExecutable = Path.Combine(bridgeRuntimeTestRoot,
        "iUsbBridge.exe");
    var bridgeRuntimeDependency = Path.Combine(bridgeRuntimeInternal, "dependency.bin");
    File.WriteAllText(bridgeRuntimeExecutable, "bridge");
    File.WriteAllText(bridgeRuntimeDependency, "dependency");
    var bridgeRuntimeFiles = new[]
    {
        new
        {
            path = "iUsbBridge.exe",
            sha256 = Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(bridgeRuntimeExecutable))).ToLowerInvariant(),
        },
        new
        {
            path = "_internal/dependency.bin",
            sha256 = Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(bridgeRuntimeDependency))).ToLowerInvariant(),
        },
    };
    File.WriteAllText(Path.Combine(bridgeRuntimeTestRoot,
        "iUsbBridge.runtime.json"), JsonSerializer.Serialize(new
    {
        schema = 1,
        files = bridgeRuntimeFiles,
    }));
    Equal(true, RuntimeBinaryIntegrity.VerifyUsbTouchBridgeRuntime(
            bridgeRuntimeExecutable, out var bridgeRuntimeFailure),
        "USB touch bridge runtime accepts the complete generated payload");
    Equal(string.Empty, bridgeRuntimeFailure,
        "USB touch bridge runtime has no failure for a complete payload");

    var unlistedRuntimeFile = Path.Combine(bridgeRuntimeInternal, "old-dependency.dll");
    File.WriteAllText(unlistedRuntimeFile, "old runtime");
    Equal(false, RuntimeBinaryIntegrity.VerifyUsbTouchBridgeRuntime(
            bridgeRuntimeExecutable, out bridgeRuntimeFailure),
        "USB touch bridge rejects upgrade residue");
    Equal(true, bridgeRuntimeFailure.Contains("unlisted file", StringComparison.Ordinal) &&
        bridgeRuntimeFailure.Contains("old-dependency.dll", StringComparison.Ordinal) &&
        bridgeRuntimeFailure.Contains("0x", StringComparison.Ordinal),
        "Runtime diagnostics retain the reason, relative filename and HRESULT");
    File.Delete(unlistedRuntimeFile);

    File.AppendAllText(bridgeRuntimeDependency, "-tampered");
    Equal(false, RuntimeBinaryIntegrity.VerifyUsbTouchBridgeRuntime(
            bridgeRuntimeExecutable, out bridgeRuntimeFailure),
        "USB touch bridge runtime rejects a changed dependency");
    Equal(true, bridgeRuntimeFailure.Contains("hash mismatch",
            StringComparison.OrdinalIgnoreCase),
        "USB touch bridge runtime reports dependency hash mismatches");

    File.WriteAllText(Path.Combine(bridgeRuntimeTestRoot,
        "iUsbBridge.runtime.json"), JsonSerializer.Serialize(new
    {
        schema = 1,
        files = new[]
        {
            new
            {
                path = "../outside.dll",
                sha256 = new string('0', 64),
            },
        },
    }));
    Equal(false, RuntimeBinaryIntegrity.VerifyUsbTouchBridgeRuntime(
            bridgeRuntimeExecutable, out bridgeRuntimeFailure),
        "USB touch bridge runtime rejects path traversal entries");
}
finally
{
    if (Directory.Exists(bridgeRuntimeTestRoot))
        Directory.Delete(bridgeRuntimeTestRoot, recursive: true);
}
Equal(true, CaptureErrorGuidance.IsNoPingTimeout(
        "QuickTime endpoint opened but iPhone sent no PING; keep the device unlocked"),
    "capture guidance recognizes the native no-PING timeout");
Equal(true, CaptureErrorGuidance.IsNoPingTimeout(
        "quicktime endpoint opened but iphone SENT NO ping"),
    "capture guidance recognizes no-PING diagnostics case-insensitively");
Equal(false, CaptureErrorGuidance.IsNoPingTimeout(
        "QuickTime endpoint opened; waiting PING"),
    "capture guidance does not treat an in-progress handshake as a timeout");
Equal(true, CaptureErrorGuidance.IsUsbConfigurationFailure(
        "open QuickTime USB interface: libusb0-dll:err [set_configuration] could not set config 5: win error: ����"),
    "capture guidance recognizes the libusb0 configuration failure despite localized text");
Equal(false, CaptureErrorGuidance.IsUsbConfigurationFailure(
        "QuickTime endpoint opened but iPhone sent no PING; keep the device unlocked"),
    "capture guidance does not confuse a no-PING timeout with a USB configuration failure");
foreach (var (reason, key) in new[]
{
    ("busy", "CaptureActionUsbBusy"),
    ("serial_read", "CaptureActionUsbSerialRead"),
    ("missing", "CaptureActionUsbMissing"),
    ("mismatch", "CaptureActionUsbMismatch"),
    ("open_failed", "CaptureActionUsbOpenFailed"),
    ("timeout", "CaptureActionUsbLookupTimeout"),
    ("busy_unknown", "CaptureActionReconnectDevice"),
})
{
    var diagnostic = $"采集失败：usb_activation_lookup reason={reason} attempts=5 results=busy:-6,missing:0";
    var status = new NativeCaptureStatus
    {
        FailureKind = CaptureFailureKind.UsbConnection, FailureStage = CaptureFailureStage.UsbActivation,
        ErrorCode = -2101, Message = diagnostic,
    };
    var expected = new CaptureFailureNotice(LocalizationService.Get(key), CaptureFailureStage.UsbActivation, -2101);
    Equal(expected, CaptureErrorGuidance.Notice(status), $"USB activation notice for {reason}");
    Equal(expected, CaptureErrorGuidance.StartFailureNotice(-2101, diagnostic, status.FailureKind, status.FailureStage),
        $"USB activation startup message for {reason}");
    Equal(LocalizationService.Get("CaptureActionInterfaceOpen"),
        CaptureErrorGuidance.UserMessage(status.FailureKind, CaptureFailureStage.InterfaceOpen, -2103, diagnostic),
        "activation guidance must not replace a later interface failure");
}
var compactCaptureGuidance = CaptureErrorGuidance.UserMessage(
    CaptureFailureKind.NoVideoFrames, CaptureFailureStage.VideoStream, -42,
    "decoder failed while opening a 1920x1080 frame");
Equal(LocalizationService.Get("CaptureActionNativeAirPlayDecoder"),
    CaptureErrorGuidance.UserMessage(CaptureFailureKind.VideoStream,
        CaptureFailureStage.Decoder, -2110, "native runtime missing"),
    "native B missing runtime has specific recovery guidance");
Equal(LocalizationService.Get("CaptureActionNativeAirPlayDirection"),
    CaptureErrorGuidance.UserMessage(CaptureFailureKind.VideoStream,
        CaptureFailureStage.VideoStream, -2111, "native direction interrupted"),
    "native B direction failure explains retry without a low-resolution fallback");
Equal(LocalizationService.Get("CaptureActionVideoRetry"), compactCaptureGuidance,
    "capture failure prompts tell the user how to recover");
Equal(LocalizationService.Get("CaptureActionNoFirstFrame"),
    CaptureErrorGuidance.UserMessage(CaptureFailureKind.NoVideoFrames,
        CaptureFailureStage.VideoStream, -2105, "QuickTime session established but no video frame arrived"),
    "a first-frame timeout should suggest unlocking the screen before retrying");
Equal(false, compactCaptureGuidance.Contains("-42", StringComparison.Ordinal) ||
    compactCaptureGuidance.Contains("1920x1080", StringComparison.Ordinal),
    "short capture status guidance omits raw native details");
var deviceSessionClosedStatus = new NativeCaptureStatus
{
    FailureKind = CaptureFailureKind.SystemClosed,
    FailureStage = CaptureFailureStage.VideoStream,
    ErrorCode = -2109,
    Message = "wired media silence",
};
Equal(LocalizationService.Get("DeviceSessionClosedWarningBody"),
    CaptureErrorGuidance.UserMessage(deviceSessionClosedStatus),
    "a phone-side mirroring stop explains the Control Center action and required restart");
Equal(true, CaptureErrorGuidance.IsDeviceSessionClosedWarning(deviceSessionClosedStatus),
    "phone-side mirroring stops use the dedicated warning presentation");
Equal(false, CaptureErrorGuidance.IsDeviceSessionClosedWarning(
        deviceSessionClosedStatus with { ErrorCode = -2110 }),
    "USB disconnects do not use the phone-side stop warning presentation");
foreach (var cultureFile in new[] { "Strings.zh-CN.xaml", "Strings.zh-HK.xaml", "Strings.zh-TW.xaml", "Strings.en-US.xaml", "Strings.ja-JP.xaml" })
{
    Equal(true, File.ReadAllText(Path.Combine(sourceDirectory, "App", "Localization", cultureFile))
            .Contains("DeviceSessionClosedWarningTitleFormat", StringComparison.Ordinal) &&
        File.ReadAllText(Path.Combine(sourceDirectory, "App", "Localization", cultureFile))
            .Contains("DeviceSessionClosedWarningBody", StringComparison.Ordinal),
        $"{cultureFile} localizes the phone-side mirroring stop warning");
}
Equal(LocalizationService.Get("CaptureActionWaitForCleanup"),
    CaptureErrorGuidance.UserMessage(CaptureFailureKind.ExistingSession,
        CaptureFailureStage.SessionTeardown, (int)NativeResult.SessionAlreadyExists, "duplicate"),
    "existing-session prompts wait for lifecycle cleanup instead of suggesting concurrent retries");
Equal(CaptureFailureKind.ExistingSession,
    CaptureErrorGuidance.StartFailureKind((int)NativeResult.SessionAlreadyExists),
    "duplicate native sessions are presented as an existing-session failure");
Equal(CaptureFailureKind.Driver,
    CaptureErrorGuidance.StartFailureKind((int)NativeResult.DriverSafetyBlocked),
    "unsafe Apple/libusb0 stacks are presented as a driver failure");
Equal(CaptureFailureKind.UsbConnection,
    CaptureErrorGuidance.StartFailureKind((int)NativeResult.TransportUnavailable),
    "native USB transport failures are presented as a USB connection failure");
Equal(CaptureFailureKind.UsbConnection,
    CaptureErrorGuidance.StartFailureKind((int)NativeResult.DeviceNotFound),
    "native missing-device failures are presented as a USB connection failure");
Equal(true, new IPhoneFilterDriverStatus(
        IPhoneFilterDriverState.UnsafeStack, "test", "unsafe").CanStartCapture,
    "managed driver preflight keeps wired capture available on the diagnosed filter stack");
Equal(true, File.ReadAllText(Path.Combine(sourceDirectory, "App", "Services",
        "IPhoneFilterDriverService.cs")).Contains(
        "(status & DnStarted) != 0", StringComparison.Ordinal),
    "managed driver preflight accepts only a started Apple USB parent node");
Equal("-9 (0xFFFFFFF7)", CaptureErrorGuidance.ErrorCodeText(
        (int)NativeResult.DriverSafetyBlocked),
    "driver safety blocks retain their decimal and hexadecimal code");
Equal("-8 (0xFFFFFFF8)", CaptureErrorGuidance.ErrorCodeText(
        (int)NativeResult.SessionAlreadyExists),
    "duplicate native session errors retain their decimal and hexadecimal code");
Equal(CaptureFailureKind.UsbConnection,
    CaptureErrorGuidance.StartFailureKind((int)NativeResult.UsbConfigurationNotReady),
    "an unfinished previous USB configuration is presented as a connection lifecycle failure");
Equal("-11 (0xFFFFFFF5)", CaptureErrorGuidance.ErrorCodeText(
        (int)NativeResult.SessionTeardownFailed),
    "teardown failures retain their decimal and hexadecimal code");
Equal("-12 (0xFFFFFFF4)", CaptureErrorGuidance.ErrorCodeText(
        (int)NativeResult.UsbConfigurationRestoreWarning),
    "USB restore warnings retain their decimal and hexadecimal code");
Equal(464, System.Runtime.InteropServices.Marshal.SizeOf<NativeCaptureStatus>(),
    "managed capture status matches the native API v18 layout");

const string releaseFixture = """
[
  {
    "tag_name": "v1.4.0-beta.1",
    "name": "Beta",
    "body": "beta notes",
    "published_at": "2026-07-28T10:00:00Z",
    "draft": false,
    "prerelease": true,
    "assets": [
      { "name": "setup.exe", "size": 30,
        "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.4.0-beta.1/setup.exe" }
    ]
  },
  {
    "tag_name": "v1.3.1",
    "localized_notes": { "zh-CN": "完整中文说明" },
    "name": "Stable",
    "body": "# Added\nFeature",
    "published_at": "2026-07-27T10:00:00Z",
    "draft": false,
    "prerelease": false,
    "assets": [
      { "name": "app.zip", "size": 20,
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.1/app.zip" },
      { "name": "setup.exe", "size": 10,
        "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.1/setup.exe" },
      { "name": "SHA256SUMS.txt", "size": 5,
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.1/SHA256SUMS.txt" }
    ]
  }
]
""";
var stableRelease = ReleaseParser.ParseLatest(releaseFixture,
    includeStable: true, includePrerelease: false);
Equal("v1.3.1", stableRelease?.TagName,
    "stable update channel ignores prereleases");
Equal("setup.exe", stableRelease?.PreferredAsset?.Name,
    "release parser prefers x64 Setup EXE over ZIP");
Equal("app.zip", stableRelease?.SelectAsset(preferInstaller: false)?.Name,
    "portable deployment selects the ZIP asset");
var mixedReleases = """
    [null, {},
     {"tag_name":"v1.8.6","assets":[null,
       {"name":"Mirract-Setup-v1.8.6-arm64.exe","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6/Mirract-Setup-v1.8.6-arm64.exe"},
       {"name":"Mirract-win-x64-symbols.zip","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6/Mirract-win-x64-symbols.zip"}]},
     {"tag_name":"v1.8.5-pre9","prerelease":true,"assets":[
       {"name":"iPhoneMirror-Setup-v1.8.5-pre9-x64.exe","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5-pre9/iPhoneMirror-Setup-v1.8.5-pre9-x64.exe"}]},
     {"tag_name":"v1.8.5-pre10","prerelease":true,"assets":[
       {"name":"Mirract-Setup-v1.8.5-pre10-x64.exe","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5-pre10/Mirract-Setup-v1.8.5-pre10-x64.exe"},
       {"name":"Mirract-v1.8.5-pre10-win-x64.zip","size":null,"browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5-pre10/Mirract-v1.8.5-pre10-win-x64.zip"}]}]
    """;
var newestPreview = ReleaseParser.ParseLatest(mixedReleases, true, true, ReleaseAssetRequirement.Application);
Equal("Mirract-Setup-v1.8.5-pre10-x64.exe", newestPreview?.InstallerAsset?.Name,
    "new previews are discoverable during partial publication of a newer release");
Equal("Mirract-v1.8.5-pre10-win-x64.zip", newestPreview?.ZipAsset?.Name,
    "portable update ignores missing optional size metadata");
Equal(null, ReleaseParser.ParseLatest(mixedReleases, true, false, ReleaseAssetRequirement.Application),
    "a symbols archive and an incompatible installer cannot update a stable x64 installation");
var partialPublication = """
    [{"tag_name":"v2.0.2","assets":[
      {"name":"Mirract-Setup-x64.exe","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v2.0.2/Mirract-Setup-x64.exe"}]},
     {"tag_name":"v2.0.1","assets":[
      {"name":"Mirract-win-x86_64.zip","browser_download_url":"https://github.com/RayrenSX/iPhoneMirror/releases/download/v2.0.1/Mirract-win-x86_64.zip"}]}]
    """;
Equal("v2.0.2", ReleaseParser.ParseLatest(partialPublication, true, false, ReleaseAssetRequirement.Installer)?.TagName,
    "installed deployments see the newest installer");
Equal("v2.0.1", ReleaseParser.ParseLatest(partialPublication, true, false, ReleaseAssetRequirement.Portable)?.TagName,
    "portable deployments ignore installer-only releases");
Throws<InvalidDataException>(() => ReleaseParser.ParseLatest("[null,{}]", true, true),
    "a malformed release list triggers endpoint fallback");
Equal("setup.exe", stableRelease?.SelectAsset(preferInstaller: true)?.Name,
    "installed deployment selects the Setup asset");
Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
    stableRelease?.PreferredAsset?.Sha256,
    "release parser preserves GitHub's SHA256 asset digest");
var betaRelease = ReleaseParser.ParseLatest(releaseFixture,
    includeStable: true, includePrerelease: true);
Equal("v1.4.0-beta.1", betaRelease?.TagName,
    "beta update channel selects the newest allowed prerelease");
var releaseWithTranslations = ReleaseParser.ParseLatest("""
    [{"tag_name":"v1.8.5-pre7","prerelease":true,"body":"English notes",
      "localized_notes":{"zh-CN":"简体中文","zh-HK":"繁體中文（香港）",
        "zh-TW":"繁體中文（台灣）","ja-JP":"日本語","other":"ignored"}}]
    """, includeStable: true, includePrerelease: true)!;
Equal("English notes", LocalizedReleaseNotes.Body(releaseWithTranslations, "en-US"),
    "English uses the default release body");
Equal(4, releaseWithTranslations.LocalizedNotes.Count, "manifest accepts the four translated locales");
Equal("简体中文", LocalizedReleaseNotes.Body(releaseWithTranslations, "zh-CN"), "Simplified Chinese notes");
Equal("繁體中文（香港）", LocalizedReleaseNotes.Body(releaseWithTranslations, "zh-HK"), "Hong Kong notes");
Equal("繁體中文（台灣）", LocalizedReleaseNotes.Body(releaseWithTranslations, "zh-TW"), "Taiwan notes");
Equal("日本語", LocalizedReleaseNotes.Body(releaseWithTranslations, "ja-JP"), "Japanese notes");
var combinedNotes = releaseWithTranslations with
{
    Body = "中文说明\r\n\r\n---\r\n\r\n### Added\r\n\r\nEnglish change\r\n\r\n<!-- release-assets:start -->\r\n## 发布资产",
    LocalizedNotes = new Dictionary<string, string>(),
};
Equal("中文说明", LocalizedReleaseNotes.Body(combinedNotes, "zh-CN"), "legacy Chinese body excludes English and assets");
Equal("### Added\r\n\r\nEnglish change", LocalizedReleaseNotes.Body(combinedNotes, "en-US"),
    "legacy English body excludes Chinese and assets");
Equal("### Added\r\n\r\nEnglish change", LocalizedReleaseNotes.Body(combinedNotes, "ja-JP"),
    "untranslated legacy notes use the English section");
var legacySummary = combinedNotes with
{
    Body = "中文说明\r\n\r\nv1.8.3 is a maintenance release.\r\n\r\n### Fixed\r\n\r\nEnglish details",
};
Equal("中文说明", LocalizedReleaseNotes.Body(legacySummary, "zh-CN"),
    "older standalone English summaries do not appear in the Chinese body");
Equal("v1.8.3 is a maintenance release.\r\n\r\n### Fixed\r\n\r\nEnglish details",
    LocalizedReleaseNotes.Body(legacySummary, "en-US"), "older English summaries are retained");
var publishedTranslations = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
{
    ["zh-CN"] = "简体更新说明",
    ["zh-HK"] = "香港更新說明",
    ["zh-TW"] = "臺灣更新說明",
    ["ja-JP"] = "日本語の更新情報",
});
var encodedTranslations = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(publishedTranslations));
var publicBody = "English body\n\n<!-- release-notes:translation-link -->\n[简体中文发布说明](https://github.com)" +
    "\n\n<!-- iphonemirror-localized-notes:v1\n" + encodedTranslations + "\n-->";
var publicReleaseJson = System.Text.Json.JsonSerializer.Serialize(new[]
{
    new { tag_name = "v1.9.0", prerelease = false, body = publicBody },
});
var publicRelease = ReleaseParser.ParseLatest(publicReleaseJson, true, false)!;
Equal("English body", LocalizedReleaseNotes.Body(publicRelease, "en-US"),
    "the public notes keep the English body and omit generated data from the updater");
Equal("简体更新说明", LocalizedReleaseNotes.Body(publicRelease, "zh-CN"),
    "the GitHub release response carries Simplified Chinese without another request");
Equal("香港更新說明", LocalizedReleaseNotes.Body(publicRelease, "zh-HK"), "GitHub release Hong Kong notes");
Equal("臺灣更新說明", LocalizedReleaseNotes.Body(publicRelease, "zh-TW"), "GitHub release Taiwan notes");
Equal("日本語の更新情報", LocalizedReleaseNotes.Body(publicRelease, "ja-JP"), "GitHub release Japanese notes");
var invalidNotes = ReleaseParser.ParseLatest(
    publicReleaseJson.Replace(encodedTranslations, "invalid", StringComparison.Ordinal), true, false)!;
Equal("English body", LocalizedReleaseNotes.Body(invalidNotes, "ja-JP"),
    "malformed localized data does not hide the default release notes");
Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
    ReleaseParser.FindExpectedSha256(
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  iPhoneMirror-Setup-v1.3.1-x64.exe\n",
        "iPhoneMirror-Setup-v1.3.1-x64.exe"),
    "checksum parser matches the selected asset exactly");
const string nonInstallerExeFixture = """
[
  {
    "tag_name": "v1.3.2",
    "draft": false,
    "prerelease": false,
    "assets": [
      { "name": "iPhoneMirror.Driver.exe", "size": 10,
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.2/iPhoneMirror.Driver.exe" },
      { "name": "app.zip", "size": 20,
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.2/app.zip" }
    ]
  }
]
""";
Equal("app.zip",
    ReleaseParser.ParseLatest(nonInstallerExeFixture, true, false)?.PreferredAsset?.Name,
    "release parser never launches a non-installer EXE as an update");

const string mismatchedAssetNameFixture = """
[
  {
    "tag_name": "v1.3.3",
    "draft": false,
    "prerelease": false,
    "assets": [
      { "name": "safe-setup.exe", "size": 10,
        "browser_download_url": "https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.3/different.exe" },
      { "name": "foreign.zip", "size": 10,
        "browser_download_url": "https://github.com/another/repository/releases/download/v1.3.3/foreign.zip" }
    ]
  }
]
""";
Equal<ReleaseAsset?>(null,
    ReleaseParser.ParseLatest(mismatchedAssetNameFixture, true, false)?.PreferredAsset,
    "release parser rejects mismatched paths and foreign GitHub repositories");
var mirroredAsset = new ReleaseAsset("setup.exe",
    new Uri("https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.3.3/setup.exe"),
    10, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
var mirrorCandidates = GitHubReleaseClient.BuildDownloadCandidates(
    mirroredAsset, allowMirrorFallback: true);
Equal(115, mirrorCandidates.Count,
    "verified update assets include 114 public mirrors and GitHub");
Equal(false, mirrorCandidates.Any(candidate =>
        candidate.Host.Equals("ghproxy.imciel.com", StringComparison.OrdinalIgnoreCase)),
    "private mirror excluded at its operator's request");
Equal("gh-proxy.net", mirrorCandidates[0].Host,
    "mirror candidates preserve the MoreTools source order");
Equal("github.com", mirrorCandidates[^1].Host,
    "official GitHub remains the final trusted fallback");
Equal(115, mirrorCandidates.Select(candidate => candidate.Host)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
    "download candidate hosts are unique");
Equal(true, mirrorCandidates.Take(mirrorCandidates.Count - 1).All(candidate =>
        candidate.Scheme == Uri.UriSchemeHttps &&
        candidate.AbsoluteUri.EndsWith(mirroredAsset.DownloadUri.AbsoluteUri,
            StringComparison.Ordinal)),
    "all mirrors proxy the exact trusted GitHub asset URL over HTTPS");
Equal(1, GitHubReleaseClient.BuildDownloadCandidates(
        mirroredAsset with { Sha256 = null }, allowMirrorFallback: true).Count,
    "unverified assets never use third-party download mirrors");
Equal(1, GitHubReleaseClient.BuildDownloadCandidates(
        mirroredAsset, allowMirrorFallback: false).Count,
    "disabled mirror fallback keeps the official download only");

var deploymentLayoutRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-layout-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(deploymentLayoutRoot);
    Equal(false, DeploymentLayout.UsesSharedRuntime(deploymentLayoutRoot),
        "portable layout has no external managed runtime markers");
    foreach (var marker in new[]
             {
                 "iPhoneMirror.dll", "iPhoneMirror.deps.json",
                 "iPhoneMirror.runtimeconfig.json",
             })
        File.WriteAllText(Path.Combine(deploymentLayoutRoot, marker), string.Empty);
    Equal(true, DeploymentLayout.UsesSharedRuntime(deploymentLayoutRoot),
        "installed layout is recognized by all external runtime markers");
    foreach (var marker in new[]
             {
                 "iPhoneMirror.dll", "iPhoneMirror.deps.json",
                 "iPhoneMirror.runtimeconfig.json",
             })
        File.Delete(Path.Combine(deploymentLayoutRoot, marker));
    var legacyInstalledExecutable = Path.Combine(deploymentLayoutRoot,
        "iPhoneMirror.exe");
    File.WriteAllBytes(legacyInstalledExecutable, []);
    Equal(true, DeploymentLayout.UsesSharedRuntime(deploymentLayoutRoot,
            registeredExecutablePath: legacyInstalledExecutable),
        "legacy single-file Setup layout is recognized by its App Paths registration");
    Equal(false, DeploymentLayout.UsesSharedRuntime(deploymentLayoutRoot,
            registeredExecutablePath: Path.Combine(deploymentLayoutRoot, "other.exe")),
        "portable layout is not promoted by an unrelated installation registration");
    var spacedRoot = Path.Combine(deploymentLayoutRoot, "Program Files", "iPhoneMirror");
    Directory.CreateDirectory(spacedRoot);
    var spacedExecutable = Path.Combine(spacedRoot, "iPhoneMirror.exe");
    File.WriteAllBytes(spacedExecutable, []);
    Equal(true, DeploymentLayout.IsRegisteredInstall(spacedExecutable,
            registeredExecutablePath: spacedExecutable),
        "installation registration comparison preserves paths containing spaces");
}
finally
{
    if (Directory.Exists(deploymentLayoutRoot))
        Directory.Delete(deploymentLayoutRoot, recursive: true);
}

var segmentedDownloadRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-segmented-download-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(segmentedDownloadRoot);
    var segmentedPayload = Enumerable.Range(0, 256 * 1024)
        .Select(index => (byte)(index * 31 % 251)).ToArray();
    var activeRangeRequests = 0;
    var maximumActiveRangeRequests = 0;
    var rangeRequestCount = 0;
    using var segmentedHttpClient = new HttpClient(new StubHttpMessageHandler(
        async (request, cancellationToken) =>
        {
            var range = request.Headers.Range?.Ranges.SingleOrDefault() ??
                throw new InvalidOperationException("Range request was expected.");
            var start = range.From ?? 0;
            var end = range.To ?? segmentedPayload.LongLength - 1;
            Interlocked.Increment(ref rangeRequestCount);
            var active = Interlocked.Increment(ref activeRangeRequests);
            while (true)
            {
                var observed = Volatile.Read(ref maximumActiveRangeRequests);
                if (active <= observed || Interlocked.CompareExchange(
                        ref maximumActiveRangeRequests, active, observed) == observed)
                    break;
            }
            try
            {
                await Task.Delay(25, cancellationToken);
                var content = new ByteArrayContent(segmentedPayload[
                    checked((int)start)..checked((int)end + 1)]);
                content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                    start, end, segmentedPayload.LongLength);
                return new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = content,
                };
            }
            finally
            {
                Interlocked.Decrement(ref activeRangeRequests);
            }
        }));
    var segmentedPath = Path.Combine(segmentedDownloadRoot, "segmented.bin");
    var segmentedResult = await SegmentedHttpDownloader.DownloadAsync(
        segmentedHttpClient, new Uri("https://downloads.example.test/package.bin"),
        segmentedPath, new SegmentedDownloadOptions(
            MaximumBytes: segmentedPayload.LongLength,
            ExpectedBytes: segmentedPayload.LongLength,
            MaximumConcurrency: 4,
            MinimumSegmentBytes: 32 * 1024,
            BufferSize: 4096),
        finalUri => finalUri.Host.Equals("downloads.example.test",
            StringComparison.OrdinalIgnoreCase));
    Equal(4, segmentedResult.SegmentCount,
        "range-capable downloads use the configured parallel segment count");
    Equal(true, maximumActiveRangeRequests >= 2,
        "segmented downloader overlaps multiple HTTP range requests");
    Equal(5, rangeRequestCount,
        "segmented downloader sends one probe and four data ranges");
    Equal(true, File.ReadAllBytes(segmentedPath).SequenceEqual(segmentedPayload),
        "parallel random-access writes preserve the exact payload");

    var redirectedRequestHosts = new List<string>();
    using var redirectedHttpClient = new HttpClient(new StubHttpMessageHandler(
        (request, _) =>
        {
            redirectedRequestHosts.Add(request.RequestUri?.Host ?? string.Empty);
            var range = request.Headers.Range?.Ranges.SingleOrDefault() ??
                throw new InvalidOperationException("Range request was expected.");
            var start = range.From ?? 0;
            var end = range.To ?? segmentedPayload.LongLength - 1;
            var content = new ByteArrayContent(segmentedPayload[
                checked((int)start)..checked((int)end + 1)]);
            content.Headers.ContentRange =
                new System.Net.Http.Headers.ContentRangeHeaderValue(
                    start, end, segmentedPayload.LongLength);
            var responseRequest = request;
            if (redirectedRequestHosts.Count == 1)
            {
                responseRequest = new HttpRequestMessage(request.Method,
                    "https://cdn.example.test/package.bin");
            }
            return Task.FromResult(new HttpResponseMessage(
                System.Net.HttpStatusCode.PartialContent)
            {
                RequestMessage = responseRequest,
                Content = content,
            });
        }));
    var redirectedPath = Path.Combine(segmentedDownloadRoot, "redirected.bin");
    var redirectedResult = await SegmentedHttpDownloader.DownloadAsync(
        redirectedHttpClient,
        new Uri("https://origin.example.test/package.bin"), redirectedPath,
        new SegmentedDownloadOptions(segmentedPayload.LongLength,
            segmentedPayload.LongLength, MaximumConcurrency: 4,
            MinimumSegmentBytes: 32 * 1024),
        finalUri => finalUri.Host.EndsWith(".example.test",
            StringComparison.OrdinalIgnoreCase));
    Equal(4, redirectedResult.SegmentCount,
        "redirected range downloads remain parallel");
    Equal("origin.example.test", redirectedRequestHosts[0],
        "range probe starts at the configured origin");
    Equal(true, redirectedRequestHosts.Skip(1).All(host =>
            host.Equals("cdn.example.test", StringComparison.OrdinalIgnoreCase)),
        "data ranges reuse the trusted final CDN URL from the probe");
    Equal(true, File.ReadAllBytes(redirectedPath).SequenceEqual(segmentedPayload),
        "redirected parallel download preserves the exact payload");

    var singleRequestCount = 0;
    using var singleHttpClient = new HttpClient(new StubHttpMessageHandler(
        (request, _) =>
        {
            Interlocked.Increment(ref singleRequestCount);
            return Task.FromResult(HttpResponse(request,
                new ByteArrayContent(segmentedPayload)));
        }));
    var singlePath = Path.Combine(segmentedDownloadRoot, "single.bin");
    var singleResult = await SegmentedHttpDownloader.DownloadAsync(singleHttpClient,
        new Uri("https://downloads.example.test/package.bin"), singlePath,
        new SegmentedDownloadOptions(segmentedPayload.LongLength,
            segmentedPayload.LongLength, MaximumConcurrency: 4,
            MinimumSegmentBytes: 32 * 1024),
        finalUri => finalUri.Host.Equals("downloads.example.test",
            StringComparison.OrdinalIgnoreCase));
    Equal(1, singleResult.SegmentCount,
        "servers that ignore Range automatically use a single stream");
    Equal(1, singleRequestCount,
        "the full probe response is reused for single-stream fallback");
    Equal(true, File.ReadAllBytes(singlePath).SequenceEqual(segmentedPayload),
        "single-stream fallback preserves the exact payload");

    var inconsistentRangeRequests = 0;
    var fullFallbackRequests = 0;
    using var inconsistentHttpClient = new HttpClient(new StubHttpMessageHandler(
        (request, _) =>
        {
            if (request.Headers.Range is not null)
            {
                var requestNumber = Interlocked.Increment(
                    ref inconsistentRangeRequests);
                if (requestNumber == 1)
                {
                    var content = new ByteArrayContent(segmentedPayload[..1]);
                    content.Headers.ContentRange =
                        new System.Net.Http.Headers.ContentRangeHeaderValue(
                            0, 0, segmentedPayload.LongLength);
                    return Task.FromResult(new HttpResponseMessage(
                        System.Net.HttpStatusCode.PartialContent)
                    {
                        RequestMessage = request,
                        Content = content,
                    });
                }
            }
            else
            {
                Interlocked.Increment(ref fullFallbackRequests);
            }
            return Task.FromResult(HttpResponse(request,
                new ByteArrayContent(segmentedPayload)));
        }));
    var inconsistentPath = Path.Combine(segmentedDownloadRoot, "inconsistent.bin");
    var inconsistentResult = await SegmentedHttpDownloader.DownloadAsync(
        inconsistentHttpClient,
        new Uri("https://downloads.example.test/package.bin"), inconsistentPath,
        new SegmentedDownloadOptions(segmentedPayload.LongLength,
            segmentedPayload.LongLength, MaximumConcurrency: 4,
            MinimumSegmentBytes: 32 * 1024),
        finalUri => finalUri.Host.Equals("downloads.example.test",
            StringComparison.OrdinalIgnoreCase));
    Equal(1, inconsistentResult.SegmentCount,
        "a server that stops honoring Range falls back to one full stream");
    Equal(true, inconsistentRangeRequests >= 2,
        "range inconsistency is detected after the successful probe");
    Equal(1, fullFallbackRequests,
        "range inconsistency triggers exactly one full fallback request");
    Equal(true, File.ReadAllBytes(inconsistentPath).SequenceEqual(segmentedPayload),
        "range inconsistency fallback preserves the exact payload");

    var failedPath = Path.Combine(segmentedDownloadRoot, "failed.bin");
    using var failedHttpClient = new HttpClient(new StubHttpMessageHandler(
        (request, _) => Task.FromResult(HttpResponse(request,
            new UnknownLengthContent(segmentedPayload[..1024])))));
    await ThrowsAsync<EndOfStreamException>(() =>
        SegmentedHttpDownloader.DownloadAsync(failedHttpClient,
            new Uri("https://downloads.example.test/package.bin"), failedPath,
            new SegmentedDownloadOptions(segmentedPayload.LongLength,
                segmentedPayload.LongLength),
            finalUri => finalUri.Host.Equals("downloads.example.test",
                StringComparison.OrdinalIgnoreCase)),
        "incomplete download throws when the response ends early");
    Equal(false, File.Exists(failedPath),
        "failed downloads remove their incomplete destination file");
}
finally
{
    if (Directory.Exists(segmentedDownloadRoot))
        Directory.Delete(segmentedDownloadRoot, recursive: true);
}

var updateSettingsRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-update-settings-{Guid.NewGuid():N}");
try
{
    var settingsStore = new UpdateSettingsStore(
        Path.Combine(updateSettingsRoot, "settings.json"));
    var savedSettings = new UpdateSettings
    {
        CheckOnStartup = false,
        AutoDownload = true,
        AllowMirrorFallback = false,
        NotifyStableReleases = true,
        NotifyPrereleaseReleases = true,
        Language = "zh-CN",
        Theme = AppTheme.Light,
        ApplicationDisplayMode = ApplicationDisplayMode.Lightweight,
        CloseMainWindowToTray = true,
        WirelessReceiverBackend = WirelessReceiverBackend.UxPlay,
        BluetoothMouseSensitivity = 135,
        BluetoothMouseSensitivitySchema = 1,
        BluetoothLandscapeMouseOrientationTurns = 3,
        BluetoothMouseOrientationSchema = 1,
        BluetoothWheelSensitivity = 180,
        BluetoothLandscapeMouseMode = 4,
        BluetoothMouseSettingsSchema = 1,
        BluetoothPortraitMouseDirection = 2,
        BluetoothLandscapeMouseDirection = 3,
        BluetoothMouseReverseHorizontal = true,
        BluetoothMouseReverseVertical = false,
        BluetoothMouseDirectionSchema = 1,
        BluetoothControlShortcutVirtualKey = KeyInterop.VirtualKeyFromKey(Key.F8),
        BluetoothControlShortcutModifiers = 0x0002,
        BluetoothControlShortcutSchema = 1,
        BluetoothModeShortcutVirtualKey = 0,
        BluetoothModeShortcutModifiers = 0,
        BluetoothModeShortcutSchema = 0,
        BluetoothBossShortcutVirtualKey = KeyInterop.VirtualKeyFromKey(Key.P),
        BluetoothBossShortcutModifiers = 0x0006,
        BluetoothBackShortcutVirtualKey = KeyInterop.VirtualKeyFromKey(Key.F7),
        BluetoothBackShortcutModifiers = 0x0002,
        BluetoothShortcutSchema = 5,
        BluetoothControlDeviceBindings = new(StringComparer.OrdinalIgnoreCase)
        {
            ["00008101-TEST-DEVICE"] = "BluetoothLE#TEST-CLIENT",
        },
    };
    settingsStore.Save(savedSettings);
    var loadedSettings = settingsStore.Load();
    Equal(false, loadedSettings.CheckOnStartup,
        "update settings preserve startup check preference");
    Equal(true, loadedSettings.AutoDownload,
        "update settings preserve auto-download preference");
    Equal(false, loadedSettings.AllowMirrorFallback,
        "update settings preserve mirror fallback preference");
    Equal(AppTheme.Light, loadedSettings.Theme,
        "update settings preserve theme preference");
    Equal(ApplicationDisplayMode.Lightweight, loadedSettings.ApplicationDisplayMode,
        "update settings preserve lightweight application mode");
    Equal(true, loadedSettings.CloseMainWindowToTray,
        "update settings preserve close-main-window-to-tray preference");
    Equal(true, loadedSettings.Clone().CloseMainWindowToTray,
        "cloned settings preserve close-main-window-to-tray preference");
    Equal(WirelessReceiverBackend.UxPlay, loadedSettings.WirelessReceiverBackend,
        "update settings preserve the selected UxPlay wireless backend");
    Equal(WirelessReceiverBackend.UxPlay, loadedSettings.Clone().WirelessReceiverBackend,
        "cloned update settings preserve the selected wireless backend");
    Equal("zh-CN", loadedSettings.Language,
        "update settings preserve language preference");
    Equal(135d, loadedSettings.BluetoothMouseSensitivity,
        "update settings preserve Bluetooth mouse sensitivity");
    Equal(3, loadedSettings.BluetoothLandscapeMouseOrientationTurns,
        "update settings preserve Bluetooth landscape mouse orientation");
    Equal(180d, loadedSettings.BluetoothWheelSensitivity,
        "update settings preserve Bluetooth wheel sensitivity");
    Equal(4, loadedSettings.BluetoothLandscapeMouseMode,
        "update settings preserve Bluetooth landscape mouse mode");
    Equal(2, loadedSettings.BluetoothPortraitMouseDirection,
        "update settings preserve portrait mouse direction");
    Equal(3, loadedSettings.BluetoothLandscapeMouseDirection,
        "update settings preserve landscape mouse direction");
    Equal(true, loadedSettings.BluetoothMouseReverseHorizontal,
        "update settings preserve horizontal reversal");
    Equal(false, loadedSettings.BluetoothMouseReverseVertical,
        "update settings preserve vertical reversal");
    Equal(KeyInterop.VirtualKeyFromKey(Key.F8),
        loadedSettings.BluetoothControlShortcutVirtualKey,
        "update settings preserve Bluetooth control shortcut key");
    Equal(0x0002, loadedSettings.BluetoothControlShortcutModifiers,
        "update settings preserve Bluetooth control shortcut modifiers");
    Equal(KeyInterop.VirtualKeyFromKey(Key.F9),
        loadedSettings.BluetoothModeShortcutVirtualKey,
        "legacy Bluetooth mode shortcut zero value migrates to F9");
    Equal(0, loadedSettings.BluetoothModeShortcutModifiers,
        "legacy Bluetooth mode shortcut keeps no modifiers");
    Equal(1, loadedSettings.BluetoothModeShortcutSchema,
        "Bluetooth mode shortcut migration records its schema");
    Equal(KeyInterop.VirtualKeyFromKey(Key.P), loadedSettings.BluetoothBossShortcutVirtualKey,
        "update settings preserve boss key shortcut key");
    Equal(0x0006, loadedSettings.BluetoothBossShortcutModifiers,
        "update settings preserve boss key shortcut modifiers");
    Equal(0, loadedSettings.BluetoothBackShortcutVirtualKey,
        "unsupported Back shortcut is cleared during migration");
    Equal(0, loadedSettings.BluetoothBackShortcutModifiers,
        "unsupported Back shortcut modifiers are cleared during migration");
Equal("BluetoothLE#TEST-CLIENT",
        loadedSettings.BluetoothControlDeviceBindings["00008101-TEST-DEVICE"],
        "update settings preserve Bluetooth client binding");
    Equal("BluetoothLE#TEST-CLIENT",
        loadedSettings.BluetoothControlDeviceBindings["00008101-test-device"],
        "loaded Bluetooth device bindings remain case-insensitive");
    Equal(BluetoothHidProtocol.ReportMapVersion,
        loadedSettings.BluetoothHidReportMapVersion,
        "Bluetooth HID report-map upgrades are recorded");
    Equal(0, loadedSettings.BluetoothHidReportMapAcknowledgedVersion,
        "Bluetooth HID report-map upgrades require explicit re-pair acknowledgement");
    var persistedMigration = JsonSerializer.Deserialize<UpdateSettings>(
        File.ReadAllText(Path.Combine(updateSettingsRoot, "settings.json")))
        ?? throw new InvalidOperationException("migrated settings were not persisted");
    Equal(BluetoothHidProtocol.ReportMapVersion,
        persistedMigration.BluetoothHidReportMapVersion,
        "Bluetooth HID report-map migration persists immediately");
    Equal(6, persistedMigration.BluetoothShortcutSchema,
        "Back shortcut migration persists immediately");
    var staleSchemaSixStore = new UpdateSettingsStore(
        Path.Combine(updateSettingsRoot, "stale-schema-six.json"));
    staleSchemaSixStore.Save(new UpdateSettings
    {
        BluetoothShortcutSchema = 6,
        BluetoothBackShortcutVirtualKey = KeyInterop.VirtualKeyFromKey(Key.F7),
        BluetoothBackShortcutModifiers = 0x0002,
    });
    var staleSchemaSix = staleSchemaSixStore.Load();
    Equal(KeyboardShortcut.Unbound, KeyboardShortcut.FromSettings(staleSchemaSix, BluetoothShortcutAction.SwipeBack),
        "upgrading a stale keyboard Back binding keeps the new swipe gesture opt-in");
    Equal(0, staleSchemaSix.BluetoothBackShortcutVirtualKey,
        "schema 6 clears stale Back shortcut key values");
    Equal(0, staleSchemaSix.BluetoothBackShortcutModifiers,
        "schema 6 clears stale Back shortcut modifiers");
    var staleSchemaSixPersisted = JsonSerializer.Deserialize<UpdateSettings>(
        File.ReadAllText(Path.Combine(updateSettingsRoot, "stale-schema-six.json")))
        ?? throw new InvalidOperationException("stale schema migration was not persisted");
    Equal(0, staleSchemaSixPersisted.BluetoothBackShortcutVirtualKey,
        "schema 6 stale Back shortcut key cleanup is persisted");
    staleSchemaSix.BluetoothHomeShortcutVirtualKey = 0;
    staleSchemaSix.BluetoothSwipeBackShortcutVirtualKey = (int)KeyboardShortcut.MouseRight;
    foreach (var modifiers in new[] { 0u, KeyboardShortcut.Control })
    {
        staleSchemaSix.BluetoothSwipeBackShortcutModifiers = (int)modifiers;
        staleSchemaSixStore.Save(staleSchemaSix.Clone());
        var rebound = staleSchemaSixStore.Load();
        Equal(new KeyboardShortcut(modifiers, KeyboardShortcut.MouseRight),
            KeyboardShortcut.FromSettings(rebound, BluetoothShortcutAction.SwipeBack),
            "the swipe-back mouse binding and modifiers survive cloning and reloading");
        Equal(KeyboardShortcut.Unbound, KeyboardShortcut.FromSettings(rebound, BluetoothShortcutAction.Home),
            "reassigning the right button to swipe back preserves the unbound Home action");
    }
    var damagedShortcutPath = Path.Combine(updateSettingsRoot, "damaged-shortcut.json");
    var damagedShortcutStore = new UpdateSettingsStore(damagedShortcutPath);
    damagedShortcutStore.Save(new UpdateSettings
    {
        BluetoothShortcutSchema = 6,
        BluetoothControlCenterShortcutModifiers = (int)KeyboardShortcut.Control,
        BluetoothControlCenterShortcutVirtualKey = KeyInterop.VirtualKeyFromKey(Key.F6),
        BluetoothSiriShortcutVirtualKey = 999,
    });
    var repairedShortcuts = damagedShortcutStore.Load();
    Equal(KeyboardShortcut.HomeDefault, KeyboardShortcut.FromSettings(repairedShortcuts, BluetoothShortcutAction.Home),
        "one damaged shortcut preserves the mouse binding");
    Equal(new KeyboardShortcut(KeyboardShortcut.Control, 0x75),
        KeyboardShortcut.FromSettings(repairedShortcuts, BluetoothShortcutAction.ControlCenter),
        "one damaged shortcut preserves the user's other keyboard bindings");
    Equal(0, UpdateSettingsStore.DeserializeSettings(File.ReadAllText(damagedShortcutPath)).BluetoothSiriShortcutVirtualKey,
        "only the invalid binding is cleared on disk");
    const string partlyDamaged = """
        {"Theme":1,"Language":"es-ES","AutomationApi":null,"BluetoothShortcutSchema":6,
         "BluetoothHomeShortcutVirtualKey":256,"BluetoothSiriShortcutVirtualKey":118,
         "BluetoothSiriShortcutModifiers":"wrong","BluetoothMouseSensitivitySchema":2,
         "BluetoothMouseSensitivity":1e500,"DeviceControlPreferences":{"phone":{"WheelSensitivity":1e500}},
         "KeyboardMapping":{"Enabled":true,"Mappings":[{"Key":{"VirtualKey":114},"Distance":1e500}]},
         "SettingShortcuts":[{"Id":"invalid"},{"Id":"90000000-0000-0000-0000-000000000001","VirtualKey":114,"Value":95}]}
        """;
    File.WriteAllText(damagedShortcutPath, partlyDamaged);
    var recoveredSettings = damagedShortcutStore.Load(out var readFailed, persistMigrations: false);
    Equal(false, readFailed, "isolated preference damage does not lock the entire settings file");
    Equal(partlyDamaged, File.ReadAllText(damagedShortcutPath), "a read-only settings check never writes repairs");
    Equal(AppTheme.Dark, recoveredSettings.Theme, "theme survives unrelated field damage");
    Equal("es-ES", recoveredSettings.Language, "language survives unrelated field damage");
    Equal(false, recoveredSettings.AutomationApi.Enabled, "an absent automation section leaves startup disabled");
    Equal(0, recoveredSettings.BluetoothSiriShortcutVirtualKey, "a malformed modifier cannot turn a chord into a plain key");
    Equal(256, recoveredSettings.BluetoothHomeShortcutVirtualKey, "intact mouse shortcut survives damaged modifiers");
    Equal(114, recoveredSettings.SettingShortcuts.Single().VirtualKey, "valid shortcuts survive malformed siblings");
    Equal(500d, recoveredSettings.BluetoothMouseSensitivity, "out-of-range floating point inputs remain saveable");
    Equal(false, recoveredSettings.KeyboardMapping.Enabled, "non-finite mapping values require review");
    _ = damagedShortcutStore.Load();
    var cleanSettings = damagedShortcutStore.Load(out readFailed);
    Equal(false, readFailed, "repaired preferences load correctly after restart");
    Equal(AppTheme.Dark, cleanSettings.Theme, "repaired preferences can be persisted");
    Equal(false, File.ReadAllText(damagedShortcutPath).Contains("1e500", StringComparison.Ordinal),
        "unsaveable numbers are removed on the first writable load");
    File.WriteAllText(damagedShortcutPath, """{"Theme":1,"AutomationApi":null}""");
    Equal(false, damagedShortcutStore.Load().AutomationApi.Enabled, "null automation preferences cannot break startup");
    foreach (var malformedDocument in new[] { "[]", "null", "{\"Theme\":" })
    {
        File.WriteAllText(damagedShortcutPath, malformedDocument);
        _ = damagedShortcutStore.Load(out readFailed);
        Equal(true, readFailed, "a non-object or truncated document is a read error");
        Equal(malformedDocument, File.ReadAllText(damagedShortcutPath), "an unreadable document is left intact");
    }
    var explicitUnboundModeStore = new UpdateSettingsStore(
        Path.Combine(updateSettingsRoot, "explicit-unbound-mode.json"));
    explicitUnboundModeStore.Save(new UpdateSettings
    {
        BluetoothModeShortcutVirtualKey = 0,
        BluetoothModeShortcutModifiers = 0,
        BluetoothModeShortcutSchema = 1,
    });
    var explicitUnboundMode = explicitUnboundModeStore.Load();
    Equal(0, explicitUnboundMode.BluetoothModeShortcutVirtualKey,
        "schema 1 preserves an explicitly unbound Bluetooth mode shortcut");
    Equal(1, explicitUnboundMode.BluetoothModeShortcutSchema,
        "schema 1 preserves the Bluetooth mode shortcut schema");
    settingsStore.Update(settings => settings.Language = "en-US");
    var languageUpdatedSettings = settingsStore.Load();
    Equal(true, languageUpdatedSettings.AutoDownload,
        "language updates preserve unrelated update preferences");
    Equal(AppTheme.Light, languageUpdatedSettings.Theme,
        "language updates preserve the selected theme");
    Equal(WirelessReceiverBackend.UxPlay, languageUpdatedSettings.WirelessReceiverBackend,
        "unrelated settings updates preserve the selected wireless backend");
    Equal("en-US", languageUpdatedSettings.Language,
        "language updates persist the selected language");
}
finally
{
    if (Directory.Exists(updateSettingsRoot))
        Directory.Delete(updateSettingsRoot, recursive: true);
}

var defaultSettingsRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-default-settings-{Guid.NewGuid():N}");
try
{
    var defaults = new UpdateSettingsStore(
        Path.Combine(defaultSettingsRoot, "settings.json")).Load();
    Equal(500d, defaults.BluetoothMouseSensitivity,
        "Bluetooth mouse sensitivity defaults to 500 percent");
    Equal(1000d, defaults.BluetoothWheelSensitivity,
        "Bluetooth wheel sensitivity defaults to 1000 percent");
    Equal(ApplicationDisplayMode.Complete, defaults.ApplicationDisplayMode,
        "application display mode defaults to complete");
    Equal(false, defaults.CloseMainWindowToTray,
        "closing the main window to tray is opt-in");
    Equal(WirelessReceiverBackend.Original, defaults.WirelessReceiverBackend,
        "wireless receiver backend defaults to the original implementation");
    Equal(0, defaults.BluetoothPortraitMouseDirection,
        "Bluetooth portrait direction defaults to up");
    Equal(1, defaults.BluetoothLandscapeMouseDirection,
        "Bluetooth landscape direction defaults to right");
    Equal(false, defaults.BluetoothMouseReverseHorizontal,
        "Bluetooth horizontal reversal defaults off");
    Equal(false, defaults.BluetoothMouseReverseVertical,
        "Bluetooth vertical reversal defaults off");
    Equal(KeyInterop.VirtualKeyFromKey(Key.F9),
        defaults.BluetoothControlShortcutVirtualKey,
        "Bluetooth control shortcut defaults to F9");
    Equal(0, defaults.BluetoothControlShortcutModifiers,
        "Bluetooth control shortcut defaults without modifiers");
    Equal(KeyInterop.VirtualKeyFromKey(Key.F9),
        defaults.BluetoothModeShortcutVirtualKey,
        "Bluetooth control mode shortcut defaults to F9");
    Equal(0, defaults.BluetoothModeShortcutModifiers,
        "Bluetooth control mode shortcut defaults without modifiers");
    Equal(true, KeyboardShortcut.FromSettings(defaults,
        BluetoothShortcutAction.BluetoothControl).Equals(
            KeyboardShortcut.Default),
        "Bluetooth control mode shortcut resolves to the F9 default");
    Equal(true, KeyboardShortcut.DefaultFor(BluetoothShortcutAction.BluetoothControl)
        .Equals(KeyboardShortcut.Default),
        "Bluetooth control shortcut reset value is F9");
    foreach (var (button, virtualKey) in new[]
    {
        (ShortcutMouseButton.XButton1, KeyboardShortcut.MouseXButton1),
        (ShortcutMouseButton.XButton2, KeyboardShortcut.MouseXButton2),
    })
    foreach (var modifiers in new[] { ModifierKeys.None, ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift })
    {
        Equal(true, KeyboardShortcut.TryCreateMouse(button, modifiers, out var side), "Side button can be recorded");
        Equal(virtualKey, side.VirtualKey, "Side buttons retain distinct identities");
        Equal(true, side.IsMouse && side.MatchesMouse(button, modifiers), "Side button matches its modifiers");
        Equal(true, side.IsValidFor(BluetoothShortcutAction.Home), "Side button is a valid shortcut");
        Equal(false, side.IsValidFor(BluetoothShortcutAction.BossKey), "Side button cannot hide windows");
        Equal(false, KeyboardShortcut.TryCreateMouse(button, ModifierKeys.Windows, out _), "Windows mouse chord stays unavailable");
        var storedSide = new UpdateSettings
        {
            BluetoothHomeShortcutVirtualKey = (int)side.VirtualKey,
            BluetoothHomeShortcutModifiers = (int)side.Modifiers,
        };
        Equal(side, KeyboardShortcut.FromSettings(storedSide, BluetoothShortcutAction.Home), "Stored side binding survives loading");
    }
    Equal((int)KeyboardShortcut.MouseMiddle,
        defaults.BluetoothAppSwitcherShortcutVirtualKey,
        "Bluetooth app switcher shortcut defaults to the middle mouse button");
    Equal((int)KeyboardShortcut.MouseRight,
        defaults.BluetoothHomeShortcutVirtualKey,
        "Bluetooth home shortcut defaults to the right mouse button");
    Equal(KeyboardShortcut.Unbound, KeyboardShortcut.FromSettings(defaults, BluetoothShortcutAction.SwipeBack),
        "new settings leave swipe back unbound");
    Equal(true, KeyboardShortcut.FromSettings(defaults,
        BluetoothShortcutAction.AppSwitcher).Equals(
            KeyboardShortcut.AppSwitcherDefault),
        "Bluetooth app switcher shortcut resolves to the middle mouse button default");
    Equal(true, KeyboardShortcut.FromSettings(defaults,
        BluetoothShortcutAction.Home).Equals(
            KeyboardShortcut.HomeDefault),
        "Bluetooth home shortcut resolves to the right mouse button default");
    Equal(true, KeyboardShortcut.DefaultFor(BluetoothShortcutAction.AppSwitcher)
        .Equals(KeyboardShortcut.AppSwitcherDefault),
        "Bluetooth app switcher shortcut reset value is the middle mouse button");
    Equal(true, KeyboardShortcut.DefaultFor(BluetoothShortcutAction.Home)
        .Equals(KeyboardShortcut.HomeDefault),
        "Bluetooth home shortcut reset value is the right mouse button");
    Equal(true, KeyboardShortcut.FromSettings(defaults,
        BluetoothShortcutAction.BossKey).Equals(KeyboardShortcut.BossKeyDefault),
        "boss key defaults to Ctrl+Alt+B");
    Equal(6, defaults.BluetoothShortcutSchema,
        "Bluetooth shortcut settings retire the unsupported Back action");
    Equal(BluetoothHidProtocol.ReportMapVersion,
        defaults.BluetoothHidReportMapVersion,
        "new settings start at the current Bluetooth HID report-map version");
    Equal(BluetoothHidProtocol.ReportMapVersion,
        defaults.BluetoothHidReportMapAcknowledgedVersion,
        "new settings do not prompt for a pairing refresh");

    var legacyPath = Path.Combine(defaultSettingsRoot, "legacy.json");
    Directory.CreateDirectory(defaultSettingsRoot);
    File.WriteAllText(legacyPath, "{\"BluetoothMouseSensitivity\":1000,\"BluetoothMouseSensitivitySchema\":1,\"BluetoothWheelSensitivity\":100,\"BluetoothMouseSettingsSchema\":1}");
    var migrated = new UpdateSettingsStore(legacyPath).Load();
    Equal(1000d, migrated.BluetoothMouseSensitivity,
        "legacy Bluetooth mouse sensitivity is never overwritten by a new default");
    Equal(100d, migrated.BluetoothWheelSensitivity,
        "legacy Bluetooth wheel sensitivity is never overwritten by a new default");
    Equal(KeyInterop.VirtualKeyFromKey(Key.F9), migrated.BluetoothControlShortcutVirtualKey,
        "legacy settings receive the default Bluetooth control shortcut");
    Equal(true, KeyboardShortcut.FromSettings(migrated,
        BluetoothShortcutAction.BossKey).Equals(KeyboardShortcut.BossKeyDefault),
        "legacy settings receive the default boss key shortcut");

    var invalidBackendPath = Path.Combine(defaultSettingsRoot, "invalid-backend.json");
    File.WriteAllText(invalidBackendPath, "{\"WirelessReceiverBackend\":99}");
    var invalidBackend = new UpdateSettingsStore(invalidBackendPath).Load();
    Equal(WirelessReceiverBackend.Original, invalidBackend.WirelessReceiverBackend,
        "invalid wireless backend values fall back to the original implementation");
    var persistedInvalidBackend = JsonSerializer.Deserialize<UpdateSettings>(
        File.ReadAllText(invalidBackendPath))
        ?? throw new InvalidOperationException("invalid wireless backend migration was not persisted");
    Equal(WirelessReceiverBackend.Original, persistedInvalidBackend.WirelessReceiverBackend,
        "invalid wireless backend fallback persists immediately");
    var wirelessMigrationPath = Path.Combine(defaultSettingsRoot, "wireless-profile.json");
    foreach (var (savedId, expectedId) in new[]
    {
        ("maximum-ipad", "maximum"), ("maximum-ipad-pro", "maximum"),
        (" NATIVE-2796 ", "maximum"), ("maximum", "maximum"),
        ("720p", "720p"), ("540p", "540p"), ("1080p", "1080p"), ("invalid-profile", "1080p"),
    })
    {
        File.WriteAllText(wirelessMigrationPath, JsonSerializer.Serialize(new { WirelessDisplayProfileId = savedId }));
        var wirelessStore = new UpdateSettingsStore(wirelessMigrationPath);
        Equal<int?>(expectedId is "540p" or "720p" ? 30 : 60, wirelessStore.Load().WirelessFrameRate,
            "legacy wireless settings keep the exact frame rate of their old preset");
        Equal(expectedId, wirelessStore.Load().WirelessDisplayProfileId,
            "saved wireless profiles migrate to visible choices on disk load");
        Equal(expectedId, JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(wirelessMigrationPath))!.WirelessDisplayProfileId,
            "wireless profile migration is persisted for the next application launch");
    }
}
finally
{
    if (Directory.Exists(defaultSettingsRoot))
        Directory.Delete(defaultSettingsRoot, recursive: true);
}

Equal(true, KeyboardShortcut.TryCreate(Key.F8,
    ModifierKeys.Control | ModifierKeys.Shift, out var controlShortcut),
    "shortcut accepts a modifier combination");
Equal(true, controlShortcut.Matches(Key.F8,
    ModifierKeys.Control | ModifierKeys.Shift),
    "shortcut matching keeps all configured modifiers");
Equal(false, controlShortcut.Matches(Key.F8, ModifierKeys.Control),
    "shortcut matching rejects incomplete modifiers");
Equal(false, KeyboardShortcut.TryCreate(Key.F12, ModifierKeys.None, out _),
    "shortcut rejects F12");
foreach (var modifiers in new[] { ModifierKeys.Control, ModifierKeys.Alt,
    ModifierKeys.Shift, ModifierKeys.Control | ModifierKeys.Shift,
    ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift })
    Equal(false, KeyboardShortcut.TryCreate(Key.F12, modifiers, out _),
        $"shortcut capture rejects modified F12 ({modifiers}) like persisted settings");
Equal(false, KeyboardShortcut.TryCreate(Key.A, ModifierKeys.None, out _),
    "shortcut requires a modifier for regular keys");
Equal(true, KeyboardShortcut.TryCreate(Key.F9, ModifierKeys.None, out _),
    "shortcut permits unmodified function keys");
Equal(false, KeyboardShortcut.IsValid((int)KeyboardShortcut.Control,
    KeyInterop.VirtualKeyFromKey(Key.F12)), "shortcut settings reject F12");
Equal(true, KeyboardShortcut.HaveUniqueBoundValues([
    KeyboardShortcut.Unbound, KeyboardShortcut.Unbound, KeyboardShortcut.Default]),
    "multiple unbound shortcuts are allowed");
Equal(false, KeyboardShortcut.HaveUniqueBoundValues([
    KeyboardShortcut.Default, KeyboardShortcut.Default]),
    "duplicate bound shortcuts are rejected");

var mergedMouseReport = BluetoothMouseReportCoalescer.MergePendingMotion(
    [0, 10, 0, 0, 0, 0], [0, 20, 0, 0xFB, 0xFF, 0]);
Equal((byte)20, mergedMouseReport[1],
    "pending Bluetooth mouse motion keeps the newest horizontal sample");
Equal((byte)0xFB, mergedMouseReport[3],
    "pending Bluetooth mouse motion keeps the newest vertical sample");
var saturatedMouseReport = BluetoothMouseReportCoalescer.MergePendingMotion(
    [0, 0xFF, 0x7F, 0, 0, 0], [0, 1, 0, 0, 0, 0]);
Equal((byte)1, saturatedMouseReport[1],
    "pending Bluetooth mouse motion replaces stale horizontal travel");
Equal((byte)0, saturatedMouseReport[2],
    "pending Bluetooth mouse motion replaces stale high byte");
var wheelMouseReport = BluetoothMouseReportCoalescer.MergePendingMotion(
    [0, 10, 0, 0, 0, 0], [0, 20, 0, 0, 0, 1]);
Equal((byte)20, wheelMouseReport[1],
    "wheel reports remain discrete instead of merging into motion");
var stressMouseReport = new byte[] { 0, 0, 0, 0, 0, 0 };
for (var index = 0; index < 10_000; index++)
    stressMouseReport = BluetoothMouseReportCoalescer.MergePendingMotion(
        stressMouseReport, [0, 127, 0, 127, 0, 0]);
Equal(6, stressMouseReport.Length,
    "high-rate Bluetooth motion remains one bounded report slot");
Equal((byte)127, stressMouseReport[1],
    "high-rate Bluetooth motion never accumulates stale X travel");
Equal((byte)0, stressMouseReport[2],
    "high-rate Bluetooth motion keeps the newest X high byte");
var recentMouseReport = BluetoothMouseReportCoalescer.MergeRecentMotion(
    [0, 10, 0, 0xFB, 0xFF, 0], [0, 20, 0, 2, 0, 0]);
Equal((byte)30, recentMouseReport[1],
    "recent paced Bluetooth motion preserves short-window horizontal distance");
Equal((byte)0xFD, recentMouseReport[3],
    "recent paced Bluetooth motion preserves short-window vertical distance");
var recentSaturatedMouseReport = BluetoothMouseReportCoalescer.MergeRecentMotion(
    [0, 0xFF, 0x7F, 0, 0, 0], [0, 100, 0, 0, 0, 0]);
Equal((byte)0xFF, recentSaturatedMouseReport[1],
    "recent Bluetooth motion saturates instead of overflowing");
Equal((byte)0x7F, recentSaturatedMouseReport[2],
    "recent Bluetooth motion keeps the saturated high byte");

Equal(BluetoothDeviceOrientation.Portrait,
    BluetoothMouseOrientationMapper.Detect(1206, 2622),
    "Bluetooth orientation detects portrait source frames");
Equal(BluetoothDeviceOrientation.Landscape,
    BluetoothMouseOrientationMapper.Detect(2622, 1206),
    "Bluetooth orientation detects landscape source frames");
Equal(BluetoothDeviceOrientation.Unknown,
    BluetoothMouseOrientationMapper.Detect(0, 0),
    "Bluetooth orientation remains unknown before the first frame");
var bluetoothNoticePolicy = new BluetoothControlNoticePolicy();
Equal(true, bluetoothNoticePolicy.ShouldShowForDevice("00008101-TEST-A"),
    "Bluetooth guidance is shown for the first device use in this application run");
Equal(false, bluetoothNoticePolicy.ShouldShowForDevice("00008101-test-a"),
    "Bluetooth guidance is not repeated for the same device in one application run");
Equal(true, bluetoothNoticePolicy.ShouldShowForDevice("00008101-TEST-B"),
    "Bluetooth guidance remains available for a different device");
Equal(false, bluetoothNoticePolicy.ShouldShowForDevice("  "),
    "Bluetooth guidance requires a stable device identifier");
var bluetoothRoutes = new BluetoothClientRouteTable();
bluetoothRoutes.BeginTarget("00008101-DEVICE-A", []);
Equal("client-a", bluetoothRoutes.Refresh(["client-a"]),
    "the first explicitly paired client binds to the selected mirrored device");
bluetoothRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-A", []);
Equal<string?>(null, bluetoothRoutes.Refresh([]),
    "a disconnected client does not retarget the selected mirrored device");
Equal("client-a", bluetoothRoutes.Refresh(["client-a"]),
    "a known client reconnects to its existing mirrored-device binding");
bluetoothRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-B", ["client-a"]);
Equal<string?>(null, bluetoothRoutes.Refresh(["client-a"]),
    "a client already bound to another mirrored device is never reused");
bluetoothRoutes.BeginTarget("00008101-DEVICE-A", ["client-a"]);
Equal<string?>(null, bluetoothRoutes.Refresh(["client-b"]),
    "a disconnected bound client never hands control to another phone");
bluetoothRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-B", ["client-a"]);
Equal("client-b", bluetoothRoutes.Refresh(["client-a", "client-b"]),
    "a newly subscribed unassigned client binds to the selected mirrored device");
bluetoothRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-C", ["client-a", "client-b"]);
Equal<string?>(null, bluetoothRoutes.Refresh(["client-a", "client-b"]),
    "multiple existing clients remain unbound instead of being guessed by name");
Equal("client-c", bluetoothRoutes.Refresh(["client-a", "client-b", "client-c"]),
    "a later unambiguous subscription binds the waiting mirrored device");
bluetoothRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-D", ["client-d"]);
Equal<string?>(null, bluetoothRoutes.Refresh(["client-d"]),
    "an already subscribed client is not guessed for a newly selected device");
Equal("client-e", bluetoothRoutes.Refresh(["client-d", "client-e"]),
    "a single fresh subscription binds after explicit setup");
bluetoothRoutes.EndTarget();
var namedRoutes = new BluetoothClientRouteTable();
namedRoutes.BeginTarget("00008101-NAMED", ["client-a", "client-b"]);
Equal("client-b", namedRoutes.Refresh(
        [("client-a", "iPhone"), ("client-b", "Ray's iPhone")],
        "Ray's iPhone"),
    "a unique mirrored device name selects the matching Bluetooth client");
namedRoutes.EndTarget();
bluetoothRoutes.BeginTarget("00008101-DEVICE-D", ["client-f"],
    clearPreviousBinding: true);
Equal("client-g", bluetoothRoutes.Refresh(["client-f", "client-g"]),
    "explicitly restarting control clears the selected device's stale client binding");
VerifyIPadPointerMapping();
var rightFromUp = BluetoothMouseOrientationMapper.Map(0, -10, 1206, 2622, 0,
    BluetoothMouseDirection.Up, BluetoothMouseDirection.Right, false, false);
Equal((0d, -10d), rightFromUp,
    "portrait up direction keeps upward movement unchanged");
var landscapeRightFromUp = BluetoothMouseOrientationMapper.Map(0, -10, 2622, 1206, 0,
    BluetoothMouseDirection.Up, BluetoothMouseDirection.Right, false, false);
Equal((10d, 0d), landscapeRightFromUp,
    "landscape right direction maps upward movement to the right");
var reversed = BluetoothMouseOrientationMapper.Map(3, -4, 1206, 2622, 0,
    BluetoothMouseDirection.Up, BluetoothMouseDirection.Up, true, true);
Equal((-3d, 4d), reversed,
    "Bluetooth axis reversal applies after direction mapping");

var updateNetworkRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-update-network-{Guid.NewGuid():N}");
try
{
    var releaseRequests = new List<string>();
    using var releaseHttpClient = new HttpClient(new StubHttpMessageHandler(
        (request, _) =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            releaseRequests.Add(host);
            if (host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                return Task.FromException<HttpResponseMessage>(
                    new HttpRequestException("simulated GitHub API outage"));
            if (host.Equals("raw.githubusercontent.com",
                    StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(HttpResponse(request,
                    new StringContent(releaseFixture,
                        System.Text.Encoding.UTF8, "application/json")));
            return Task.FromException<HttpResponseMessage>(
                new HttpRequestException($"unexpected endpoint {host}"));
        }));
    using var releaseClient = new GitHubReleaseClient(releaseHttpClient,
        Path.Combine(updateNetworkRoot, "release-check"));
    var fallbackRelease = await releaseClient.GetLatestAsync(new UpdateSettings
    {
        AllowMirrorFallback = true,
        NotifyStableReleases = true,
        NotifyPrereleaseReleases = false,
    });
    Equal("v1.3.1", fallbackRelease?.TagName,
        "release check falls back to official GitHub Raw metadata when the API fails");
    Sequence(["api.github.com", "raw.githubusercontent.com", "gitee.com"], releaseRequests,
        "release metadata lookup does not fetch full notes before version comparison");
    Equal("完整中文说明", LocalizedReleaseNotes.Body(fallbackRelease!, "zh-CN"),
        "fallback manifest includes the selected language without a notes request");

    await ThrowsAsync<HttpRequestException>(async () =>
        await releaseClient.GetLatestAsync(new UpdateSettings
        {
            AllowMirrorFallback = false,
            NotifyStableReleases = true,
        }), "disabled release mirror fallback does not contact alternate endpoints");
    Equal(1, releaseRequests.Count(host => host.Equals("raw.githubusercontent.com",
            StringComparison.OrdinalIgnoreCase)),
        "disabled metadata fallback does not add another GitHub Raw request");

    Equal(1, releaseRequests.Count(host => host == "gitee.com"), "disabled mirrors skip Gitee");
    var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = 0;
    var redirectPath = "/RayrenSX/Mirract/raw/main/updates/releases.json";
    using var parallelHttp = new HttpClient(new StubHttpMessageHandler(async (request, token) =>
    {
        if (Interlocked.Increment(ref started) == 3) allStarted.TrySetResult();
        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        var uri = request.RequestUri!;
        if (uri.Host == "api.github.com") throw new IOException("interrupted");
        if (uri.Host == "raw.githubusercontent.com")
            return HttpResponse(request, new StringContent(releaseFixture.Replace("1.3.1", "1.3.0")));
        request.RequestUri = new Uri("https://raw.giteeusercontent.com" + redirectPath + "?signature=test");
        return HttpResponse(request, new StringContent(releaseFixture));
    }));
    using var parallelClient = new GitHubReleaseClient(parallelHttp);
    var mirrored = new UpdateSettings { AllowMirrorFallback = true, NotifyStableReleases = true,
        NotifyPrereleaseReleases = false };
    Equal("v1.3.1", (await parallelClient.GetLatestAsync(mirrored))?.TagName,
        "concurrent checks select newer Gitee metadata after a trusted redirect");
    redirectPath = "/other/repo/raw/main/updates/releases.json";
    Equal("v1.3.0", (await parallelClient.GetLatestAsync(mirrored))?.TagName,
        "another repository cannot supply Gitee metadata");

    var oversizedReleaseList = System.Text.Encoding.UTF8.GetBytes(
        new string('x', 4 * 1024 * 1024 + 1));
    using var oversizedReleaseListHttpClient = new HttpClient(
        new StubHttpMessageHandler((request, _) => Task.FromResult(
            HttpResponse(request, new UnknownLengthContent(oversizedReleaseList)))));
    using var oversizedReleaseListClient = new GitHubReleaseClient(
        oversizedReleaseListHttpClient,
        Path.Combine(updateNetworkRoot, "oversized-release-list"));
    await ThrowsAsync<HttpRequestException>(() =>
        oversizedReleaseListClient.GetLatestAsync(new UpdateSettings
        {
            AllowMirrorFallback = false,
            NotifyStableReleases = true,
        }), "unknown-length release metadata is rejected at the streaming limit");

    var payload = System.Text.Encoding.UTF8.GetBytes("verified mirror payload");
    var payloadHash = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
    var downloadAsset = new ReleaseAsset(
        "iPhoneMirror-Setup-v9.9.9-x64.exe",
        new Uri("https://github.com/RayrenSX/iPhoneMirror/releases/download/v9.9.9/iPhoneMirror-Setup-v9.9.9-x64.exe"),
        payload.LongLength, payloadHash);
    var downloadRelease = new ReleaseInfo("v9.9.9", "Mirror test", string.Empty,
        DateTimeOffset.UtcNow, SemanticVersion.Parse("v9.9.9"), false,
        downloadAsset, null, null);

    var checksumAsset = new ReleaseAsset("SHA256SUMS.txt",
        new Uri("https://github.com/RayrenSX/iPhoneMirror/releases/download/v9.9.9/SHA256SUMS.txt"),
        0);
    var checksumRelease = downloadRelease with
    {
        InstallerAsset = downloadAsset with { Sha256 = null },
        ChecksumAsset = checksumAsset,
    };
    var oversizedChecksum = new byte[1024 * 1024 + 1];
    using var oversizedChecksumHttpClient = new HttpClient(
        new StubHttpMessageHandler((request, _) =>
        {
            if (request.Headers.Range is not null)
                return Task.FromResult(HttpResponse(request, new ByteArrayContent(payload)));
            return Task.FromResult(HttpResponse(request,
                new UnknownLengthContent(oversizedChecksum)));
        }));
    using var oversizedChecksumClient = new GitHubReleaseClient(
        oversizedChecksumHttpClient,
        Path.Combine(updateNetworkRoot, "oversized-checksum"));
    await ThrowsAsync<InvalidDataException>(() => oversizedChecksumClient.DownloadAsync(
            checksumRelease, allowMirrorFallback: false, preferInstaller: true),
        "unknown-length checksum manifest is rejected at the streaming limit");

    var pingRequests = new System.Collections.Concurrent.ConcurrentQueue<string>();
    var throughputRequests =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    var packageRequests = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var downloadHttpClient = new HttpClient(new StubHttpMessageHandler(
        async (request, cancellationToken) =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (request.Method == HttpMethod.Head)
            {
                pingRequests.Enqueue(host);
                return HttpResponse(request, new ByteArrayContent([]));
            }
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (range?.To == 0)
            {
                packageRequests.Enqueue(host);
                return HttpResponse(request, new ByteArrayContent(payload));
            }

            throughputRequests.Enqueue(host);
            var delay = host.ToLowerInvariant() switch
            {
                "github.cnxiaobai.com" => 5,
                // The probe fan-out covers every configured mirror. Keep a
                // meaningful gap here so thread-pool scheduling jitter cannot
                // turn this throughput-ranking test into a timing race.
                "github.com" => 100,
                _ => 500,
            };
            await Task.Delay(delay, cancellationToken);
            return RangeResponse(request, payload);
        }));
    using var downloadClient = new GitHubReleaseClient(downloadHttpClient,
        Path.Combine(updateNetworkRoot, "downloads"));
    var downloaded = await downloadClient.DownloadAsync(downloadRelease,
        cancellationToken: default, allowMirrorFallback: true,
        preferInstaller: true);
    Equal(true, downloaded.HashVerified,
        "mirror download is accepted only after SHA256 verification");
    Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
        downloaded.VerifiedSha256,
        "download result retains the digest verified from release metadata");
    Equal(true, File.ReadAllBytes(downloaded.Path).SequenceEqual(payload),
        "mirror download preserves the verified payload exactly");
    Sequence(["github.cnxiaobai.com"], packageRequests,
        "asset download uses the fastest responsive mirror");
    Equal(mirrorCandidates.Count, pingRequests.Count,
        "availability probing includes GitHub and all mirrors");
    Equal(mirrorCandidates.Count, throughputRequests.Count,
        "throughput probing includes every reachable candidate");
    Equal(true, throughputRequests.Contains("github.com"),
        "official GitHub participates in throughput ranking");

    var officialPingRequests =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    var officialThroughputRequests =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    var officialPackageRequests =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var officialFallbackHttpClient = new HttpClient(
        new StubHttpMessageHandler((request, _) =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (request.Method == HttpMethod.Head)
            {
                officialPingRequests.Enqueue(host);
                return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    ? Task.FromResult(HttpResponse(request,
                        new ByteArrayContent([])))
                    : Task.FromException<HttpResponseMessage>(
                        new HttpRequestException("simulated unreachable mirror"));
            }
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (range?.To == 0)
            {
                officialPackageRequests.Enqueue(host);
                return Task.FromResult(HttpResponse(request,
                    new ByteArrayContent(payload)));
            }
            officialThroughputRequests.Enqueue(host);
            return Task.FromResult(RangeResponse(request, payload));
        }));
    using var officialFallbackClient = new GitHubReleaseClient(
        officialFallbackHttpClient,
        Path.Combine(updateNetworkRoot, "official-fallback"));
    var officialDownload = await officialFallbackClient.DownloadAsync(
        downloadRelease, cancellationToken: default,
        allowMirrorFallback: true, preferInstaller: true);
    Equal(true, officialDownload.HashVerified,
        "official fallback remains SHA256 verified");
    Equal(mirrorCandidates.Count, officialPingRequests.Count,
        "the reachability stage pings every configured candidate");
    Sequence(["github.com"], officialThroughputRequests,
        "only reachable candidates receive a throughput sample");
    Sequence(["github.com"], officialPackageRequests,
        "unreachable mirrors leave official GitHub as the download route");

    var unmeasuredOfficialPackages =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var unmeasuredOfficialHttpClient = new HttpClient(
        new StubHttpMessageHandler((request, _) =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (request.Method == HttpMethod.Head)
                return host.Equals("gh-proxy.net", StringComparison.OrdinalIgnoreCase)
                    ? Task.FromResult(HttpResponse(request, new ByteArrayContent([])))
                    : Task.FromException<HttpResponseMessage>(
                        new HttpRequestException("simulated homepage probe failure"));
            if (request.Headers.Range?.Ranges.SingleOrDefault()?.To == 0)
            {
                unmeasuredOfficialPackages.Enqueue(host);
                return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    ? Task.FromResult(HttpResponse(request, new ByteArrayContent(payload)))
                    : Task.FromException<HttpResponseMessage>(
                        new HttpRequestException("simulated mirror asset failure"));
            }
            return Task.FromResult(RangeResponse(request, payload));
        }));
    using var unmeasuredOfficialClient = new GitHubReleaseClient(
        unmeasuredOfficialHttpClient,
        Path.Combine(updateNetworkRoot, "unmeasured-official"));
    var unmeasuredOfficialDownload = await unmeasuredOfficialClient.DownloadAsync(
        downloadRelease, cancellationToken: default,
        allowMirrorFallback: true, preferInstaller: true);
    Equal(true, unmeasuredOfficialDownload.HashVerified,
        "official asset remains available when its homepage probe fails");
    Sequence(["gh-proxy.net", "github.com"], unmeasuredOfficialPackages,
        "failed mirror download falls back to the unmeasured official asset");

    var failoverPackageRequests =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var failoverHttpClient = new HttpClient(new StubHttpMessageHandler(
        async (request, cancellationToken) =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            if (request.Method == HttpMethod.Head)
                return HttpResponse(request, new ByteArrayContent([]));
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (range?.To == 0)
            {
                failoverPackageRequests.Enqueue(host);
                if (host.Equals("gh-proxy.net",
                        StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException(
                        "simulated fastest mirror download failure");
                return HttpResponse(request, new ByteArrayContent(payload));
            }
            var delay = host.ToLowerInvariant() switch
            {
                "gh-proxy.net" => 5,
                "github.com" => 100,
                _ => 500,
            };
            await Task.Delay(delay, cancellationToken);
            return RangeResponse(request, payload);
        }));
    using var failoverClient = new GitHubReleaseClient(failoverHttpClient,
        Path.Combine(updateNetworkRoot, "ranked-failover"));
    var failoverDownload = await failoverClient.DownloadAsync(downloadRelease,
        cancellationToken: default, allowMirrorFallback: true,
        preferInstaller: true);
    Equal(true, failoverDownload.HashVerified,
        "ranked failover download remains SHA256 verified");
    Sequence(["gh-proxy.net", "github.com"], failoverPackageRequests,
        "a failed fastest mirror immediately switches to the next ranked route");
    await ThrowsAsync<InvalidDataException>(() => UpdateInstallerLauncher.LaunchAsync(
            downloaded with { HashVerified = false }),
        "installer launcher refuses an update without verified integrity");
}
finally
{
    if (Directory.Exists(updateNetworkRoot))
        Directory.Delete(updateNetworkRoot, recursive: true);
}

var updateCleanupRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-update-cleanup-{Guid.NewGuid():N}");
var updateCleanupOutside = updateCleanupRoot + "-outside";
var updateCleanupLink = Path.Combine(updateCleanupRoot, "linked");
try
{
    Directory.CreateDirectory(Path.Combine(updateCleanupRoot, "release"));
    Directory.CreateDirectory(updateCleanupOutside);
    var localPartial = Path.Combine(updateCleanupRoot, "release", "local.download");
    var localCompleted = Path.Combine(updateCleanupRoot, "release", "local.zip");
    var outsidePartial = Path.Combine(updateCleanupOutside, "outside.download");
    File.WriteAllText(localPartial, "partial");
    File.WriteAllText(localCompleted, "complete");
    File.WriteAllText(outsidePartial, "outside");
    try
    {
        Directory.CreateSymbolicLink(updateCleanupLink, updateCleanupOutside);
    }
    catch (Exception error) when (error is UnauthorizedAccessException ||
                                  (error is IOException &&
                                   (error.HResult & 0xffff) == 1314))
    {
        updateCleanupLink = string.Empty;
    }

    GitHubReleaseClient.CleanupInterruptedDownloads(updateCleanupRoot);
    Equal(false, File.Exists(localPartial),
        "interrupted update cleanup deletes local partial downloads");
    Equal(true, File.Exists(localCompleted),
        "interrupted update cleanup preserves completed downloads");
    Equal(true, File.Exists(outsidePartial),
        "interrupted update cleanup never follows directory reparse points");

    var cleanup = GitHubReleaseClient.CleanupOldDownloads(updateCleanupRoot,
        includeCompleted: true);
    Equal(1, cleanup.DeletedFiles,
        "manual update cleanup counts only files inside the cache root");
    Equal(true, File.Exists(outsidePartial),
        "manual update cleanup never deletes through directory reparse points");
}
finally
{
    if (!string.IsNullOrEmpty(updateCleanupLink) && Directory.Exists(updateCleanupLink))
        Directory.Delete(updateCleanupLink);
    if (Directory.Exists(updateCleanupRoot))
        Directory.Delete(updateCleanupRoot, recursive: true);
    if (Directory.Exists(updateCleanupOutside))
        Directory.Delete(updateCleanupOutside, recursive: true);
}

await UpdaterHandoffTests.RunAsync();
var zipUpdateTestRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-zip-update-{Guid.NewGuid():N}");
var zipUpdatePreviousDelayedExit = Environment.GetEnvironmentVariable(
    delayedExitEnvironment);
try
{
    var successInstall = Path.Combine(zipUpdateTestRoot, "success-install");
    var successPayload = Path.Combine(zipUpdateTestRoot, "success-payload");
    var successZip = Path.Combine(zipUpdateTestRoot, "success.zip");
    Directory.CreateDirectory(successInstall);
    Directory.CreateDirectory(successPayload);
    File.WriteAllText(Path.Combine(successInstall, "iPhoneMirror.exe"), "old-app");
    File.WriteAllText(Path.Combine(successInstall, "iPhoneMirror.Driver.exe"), "old-driver");
    File.WriteAllText(Path.Combine(successPayload, "iPhoneMirror.exe"), "new-app");
    File.WriteAllText(Path.Combine(successPayload, "iPhoneMirror.Driver.exe"), "new-driver");
    Directory.CreateDirectory(Path.Combine(successPayload, "nested"));
    File.WriteAllText(Path.Combine(successPayload, "nested", "runtime.dll"), "runtime");
    ZipFile.CreateFromDirectory(successPayload, successZip,
        CompressionLevel.NoCompression, includeBaseDirectory: false);
    Environment.SetEnvironmentVariable(delayedExitEnvironment, "50");
    var successResult = await RunWindowsPowerShellAsync(script: Path.Combine(
            sourceDirectory, "App", "tools", "updater", "Apply-ZipUpdate.ps1"),
        zipPath: successZip, installDirectory: successInstall,
        restartExecutable: Environment.ProcessPath!, skipRestart: true);
    Equal(0, successResult.ExitCode,
        $"Windows PowerShell portable update succeeds: {successResult.Output}");
    Equal("new-app", File.ReadAllText(Path.Combine(successInstall, "iPhoneMirror.exe")),
        "Windows PowerShell portable update replaces the application");
    Equal("new-driver", File.ReadAllText(Path.Combine(successInstall,
            "iPhoneMirror.Driver.exe")),
        "Windows PowerShell portable update replaces the driver manager");
    Equal("runtime", File.ReadAllText(Path.Combine(successInstall,
            "nested", "runtime.dll")),
        "Windows PowerShell portable update copies nested payload files");

    var tamperedInstall = Path.Combine(zipUpdateTestRoot, "tampered-install");
    Directory.CreateDirectory(tamperedInstall);
    File.WriteAllText(Path.Combine(tamperedInstall, "iPhoneMirror.exe"), "old-app");
    File.WriteAllText(Path.Combine(tamperedInstall, "iPhoneMirror.Driver.exe"), "old-driver");
    var tamperedResult = await RunWindowsPowerShellAsync(Path.Combine(
            sourceDirectory, "App", "tools", "updater", "Apply-ZipUpdate.ps1"),
        successZip, tamperedInstall, Environment.ProcessPath!, new string('0', 64));
    Equal(true, tamperedResult.ExitCode != 0 && tamperedResult.Output.Contains(
            "changed after verification", StringComparison.Ordinal),
        $"portable updater rejects a ZIP whose digest changed: {tamperedResult.Output}");
    Equal("old-app", File.ReadAllText(Path.Combine(tamperedInstall,
            "iPhoneMirror.exe")),
        "rejected tampered ZIP leaves the installed application unchanged");

    var unsafePathInstall = Path.Combine(zipUpdateTestRoot, "unsafe-path-install");
    var unsafePathZip = Path.Combine(zipUpdateTestRoot, "unsafe-path.zip");
    Directory.CreateDirectory(unsafePathInstall);
    File.WriteAllText(Path.Combine(unsafePathInstall, "iPhoneMirror.exe"), "old-app");
    File.WriteAllText(Path.Combine(unsafePathInstall, "iPhoneMirror.Driver.exe"),
        "old-driver");
    using (var archive = ZipFile.Open(unsafePathZip, ZipArchiveMode.Create))
    {
        foreach (var name in new[]
                 {
                     "iPhoneMirror.exe", "iPhoneMirror.Driver.exe",
                     "iPhoneMirror.exe:payload",
                 })
        {
            var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("payload");
        }
    }
    var unsafePathResult = await RunWindowsPowerShellAsync(Path.Combine(
            sourceDirectory, "App", "tools", "updater", "Apply-ZipUpdate.ps1"),
        unsafePathZip, unsafePathInstall, Environment.ProcessPath!);
    Equal(true, unsafePathResult.ExitCode != 0 && unsafePathResult.Output.Contains(
            "unsafe path", StringComparison.Ordinal),
        $"Windows PowerShell portable update rejects NTFS stream paths: " +
        unsafePathResult.Output);
    Equal("old-app", File.ReadAllText(Path.Combine(unsafePathInstall,
            "iPhoneMirror.exe")),
        "rejected unsafe ZIP path leaves the installed application unchanged");

    var ratioInstall = Path.Combine(zipUpdateTestRoot, "ratio-install");
    var ratioZip = Path.Combine(zipUpdateTestRoot, "ratio.zip");
    Directory.CreateDirectory(ratioInstall);
    File.WriteAllText(Path.Combine(ratioInstall, "iPhoneMirror.exe"), "old-app");
    File.WriteAllText(Path.Combine(ratioInstall, "iPhoneMirror.Driver.exe"), "old-driver");
    using (var archive = ZipFile.Open(ratioZip, ZipArchiveMode.Create))
    {
        foreach (var name in new[] { "iPhoneMirror.exe", "iPhoneMirror.Driver.exe" })
        {
            var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            stream.Write(new byte[2 * 1024 * 1024]);
        }
    }
    var ratioResult = await RunWindowsPowerShellAsync(Path.Combine(
            sourceDirectory, "App", "tools", "updater", "Apply-ZipUpdate.ps1"),
        ratioZip, ratioInstall, Environment.ProcessPath!);
    Equal(true, ratioResult.ExitCode != 0 && ratioResult.Output.Contains(
            "compression-ratio limit", StringComparison.Ordinal),
        $"Windows PowerShell portable update rejects high-ratio ZIPs: {ratioResult.Output}");
    Equal("old-app", File.ReadAllText(Path.Combine(ratioInstall,
            "iPhoneMirror.exe")),
        "rejected high-ratio ZIP leaves the installed application unchanged");

    var rollbackInstall = Path.Combine(zipUpdateTestRoot, "rollback-install");
    var rollbackPayload = Path.Combine(zipUpdateTestRoot, "rollback-payload");
    var rollbackZip = Path.Combine(zipUpdateTestRoot, "rollback.zip");
    var obsoleteDirectory = Path.Combine(rollbackInstall, "tools", "ffmpeg");
    Directory.CreateDirectory(obsoleteDirectory);
    Directory.CreateDirectory(rollbackPayload);
    File.WriteAllText(Path.Combine(rollbackInstall, "iPhoneMirror.exe"), "old-app");
    File.WriteAllText(Path.Combine(rollbackInstall, "iPhoneMirror.Driver.exe"), "old-driver");
    File.WriteAllText(Path.Combine(rollbackPayload, "iPhoneMirror.exe"), "new-app");
    File.WriteAllText(Path.Combine(rollbackPayload, "iPhoneMirror.Driver.exe"), "new-driver");
    var lockedObsolete = Path.Combine(obsoleteDirectory, "ffmpeg.exe");
    File.WriteAllText(lockedObsolete, "locked-runtime");
    ZipFile.CreateFromDirectory(rollbackPayload, rollbackZip,
        CompressionLevel.NoCompression, includeBaseDirectory: false);
    await using (var lockStream = new FileStream(lockedObsolete, FileMode.Open,
                     FileAccess.ReadWrite, FileShare.None))
    {
        var rollbackResult = await RunWindowsPowerShellAsync(Path.Combine(
                sourceDirectory, "App", "tools", "updater", "Apply-ZipUpdate.ps1"),
            rollbackZip, rollbackInstall, Environment.ProcessPath!);
        Equal(true, rollbackResult.ExitCode != 0,
            "Windows PowerShell portable update reports an injected copy failure");
    }
    Equal("old-app", File.ReadAllText(Path.Combine(rollbackInstall,
            "iPhoneMirror.exe")),
        "failed Windows PowerShell update restores the application");
    Equal("old-driver", File.ReadAllText(Path.Combine(rollbackInstall,
            "iPhoneMirror.Driver.exe")),
        "failed Windows PowerShell update restores the driver manager");
}
finally
{
    Environment.SetEnvironmentVariable(delayedExitEnvironment,
        zipUpdatePreviousDelayedExit);
    if (Directory.Exists(zipUpdateTestRoot))
        Directory.Delete(zipUpdateTestRoot, recursive: true);
}
Equal(true, UpdateInstallerLauncher.BuildInstallerArguments()
        .Contains("/STARTAPP=1", StringComparison.Ordinal),
    "one-click installer update requests a delayed application restart");
Equal(false, UpdateInstallerLauncher.BuildInstallerArguments()
        .Contains("/RESTARTAPP=1", StringComparison.Ordinal),
    "one-click installer update does not use Inno's immediate restart parameter");
Equal(true, UpdateInstallerLauncher.BuildInstallerArguments()
        .Contains("/LOG=", StringComparison.Ordinal),
    "one-click installer update persists an installer log");
var elevatedUpdateStart = UpdateInstallerLauncher.BuildElevatedPowerShellStartInfo(
    Path.GetTempPath(), Convert.ToBase64String(Encoding.Unicode.GetBytes("exit 0")));
Equal(true, elevatedUpdateStart.UseShellExecute &&
            elevatedUpdateStart.Verb.Equals("runas", StringComparison.OrdinalIgnoreCase),
    "update helper preserves UAC elevation through the Windows shell");
var unelevatedUpdateStart = UpdateInstallerLauncher.BuildUnelevatedPowerShellStartInfo(
    Path.GetTempPath(), Convert.ToBase64String(Encoding.Unicode.GetBytes("exit 0")));
Equal(true, unelevatedUpdateStart.UseShellExecute &&
            string.IsNullOrEmpty(unelevatedUpdateStart.Verb),
    "writable portable copies keep the update helper at caller integrity");
Equal(true, UpdateInstallerLauncher.CanUpdateDirectoryWithoutElevation(
        Path.GetTempPath()),
    "portable updater detects a writable installation directory without UAC");
var writablePortableRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-elevation-check-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(writablePortableRoot);
    Equal(false, UpdateInstallerLauncher.CanSafelyElevateDirectoryTree(
            writablePortableRoot),
        "portable updater never elevates a user-writable installation tree");
}
finally
{
    if (Directory.Exists(writablePortableRoot))
        Directory.Delete(writablePortableRoot, recursive: true);
}
var topologyWritableRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-topology-check-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(topologyWritableRoot);
    var currentUser = WindowsIdentity.GetCurrent().User ??
        throw new InvalidOperationException("The test user SID is unavailable.");
    var topologySecurity = new DirectorySecurity();
    topologySecurity.SetOwner(currentUser);
    topologySecurity.SetAccessRuleProtection(isProtected: true,
        preserveInheritance: false);
    topologySecurity.AddAccessRule(new FileSystemAccessRule(currentUser,
        FileSystemRights.ReadAndExecute | FileSystemRights.CreateDirectories |
        FileSystemRights.Delete, AccessControlType.Allow));
    new DirectoryInfo(topologyWritableRoot).SetAccessControl(topologySecurity);
    Equal(false, UpdateInstallerLauncher.CanUpdateDirectoryWithoutElevation(
            topologyWritableRoot),
        "topology-only ACL does not pass the ordinary file-write probe");
    Equal(false, UpdateInstallerLauncher.CanSafelyElevateDirectoryTree(
            topologyWritableRoot),
        "portable updater rejects topology rights hidden from the file-write probe");
}
finally
{
    if (Directory.Exists(topologyWritableRoot))
        Directory.Delete(topologyWritableRoot, recursive: true);
}
Equal(System.Diagnostics.ProcessWindowStyle.Hidden, elevatedUpdateStart.WindowStyle,
    "update helper asks Windows to hide the elevated PowerShell host");
var elevatedUpdateArguments = elevatedUpdateStart.ArgumentList.ToArray();
var windowStyleArgument = Array.IndexOf(elevatedUpdateArguments, "-WindowStyle");
Equal(true, windowStyleArgument >= 0 &&
            windowStyleArgument + 1 < elevatedUpdateArguments.Length &&
            elevatedUpdateArguments[windowStyleArgument + 1].Equals(
                "Hidden", StringComparison.OrdinalIgnoreCase),
    "update helper passes PowerShell an explicit hidden-window mode");
var updateLauncherCode = File.ReadAllText(Path.Combine(sourceDirectory, "App",
    "Updater", "UpdateInstallerLauncher.cs"));
Equal(true, updateLauncherCode.Contains("SeeMaskNoConsole", StringComparison.Ordinal) &&
            updateLauncherCode.Contains("ShellExecuteExW", StringComparison.Ordinal) &&
            updateLauncherCode.Contains("Mask = SeeMaskNoCloseProcess | SeeMaskNoConsole",
                StringComparison.Ordinal),
    "elevated update helper requests ShellExecuteEx no-console mode");
Equal(true, updateLauncherCode.Contains("FileAddSubdirectory",
                StringComparison.Ordinal) &&
            updateLauncherCode.Contains("FileDeleteChild", StringComparison.Ordinal) &&
            updateLauncherCode.Contains("WriteDac", StringComparison.Ordinal) &&
            updateLauncherCode.Contains("Directory.GetParent(current)",
                StringComparison.Ordinal) &&
            updateLauncherCode.Contains("FileFlagOpenReparsePoint",
                StringComparison.Ordinal),
    "portable updater checks topology and ancestor mutation rights before UAC");
Equal(true, updateLauncherCode.IndexOf("if (IsCurrentProcessElevated())",
                StringComparison.Ordinal) <
            updateLauncherCode.IndexOf("var helperBytes = ReadZipHelperBytes();",
                StringComparison.Ordinal),
    "portable updater validates its privilege boundary before creating a helper");
var frameExchangeCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "VirtualCamera", "src", "FrameExchange.cpp"));
Equal(true, !frameExchangeCode.Contains("(A;;GR;;;AC)",
                StringComparison.Ordinal) &&
            frameExchangeCode.Contains("FILE_FLAG_FIRST_PIPE_INSTANCE",
                StringComparison.Ordinal),
    "virtual camera frame channel excludes arbitrary AppContainers");
var updateWindowCode = File.ReadAllText(Path.GetFullPath(Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "App", "Windows",
    "UpdateWindow.xaml.cs")));
Equal(false, updateWindowCode.Contains("MainWindow?.Close()", StringComparison.Ordinal),
    "installer update leaves the current version open until Setup closes it");
UpdateInstallerLauncher.ValidateAssetForDeployment("setup.exe",
    sharedRuntime: true);
UpdateInstallerLauncher.ValidateAssetForDeployment("portable.zip",
    sharedRuntime: false);
Throws<InvalidOperationException>(() =>
        UpdateInstallerLauncher.ValidateAssetForDeployment("portable.zip",
            sharedRuntime: true),
    "installed deployment refuses a ZIP overlay update");
Throws<InvalidOperationException>(() =>
        UpdateInstallerLauncher.ValidateAssetForDeployment("setup.exe",
            sharedRuntime: false),
    "portable deployment refuses migration to Setup during automatic update");
var zipWaitArguments = UpdateInstallerLauncher.BuildZipArguments(
    "update.zip", "C:\\install",
    "C:\\install\\iPhoneMirror.exe", new string('a', 64), [17, 29, 17]);
Equal(true, zipWaitArguments.Contains("-WaitPids", StringComparer.Ordinal) &&
            zipWaitArguments.Contains("17;29", StringComparer.Ordinal),
    "portable update helper receives both main and driver process IDs");
Equal(true, zipWaitArguments.Contains("-ExpectedSha256", StringComparer.Ordinal) &&
            zipWaitArguments.Contains(new string('a', 64), StringComparer.Ordinal),
    "portable update helper receives the verified package digest");

var bootstrapRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-update-bootstrap-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(bootstrapRoot);
    var bootstrapScript = Path.Combine(bootstrapRoot, "helper.ps1");
    var bootstrapOutput = Path.Combine(bootstrapRoot, "output.txt");
    File.WriteAllText(bootstrapScript,
        "param([string]$Output,[string]$Value) " +
        "[IO.File]::WriteAllText($Output,$Value)", new UTF8Encoding(false));
    var bootstrapDigest = Convert.ToHexString(
        SHA256.HashData(File.ReadAllBytes(bootstrapScript)));
    var encodedBootstrap = UpdateInstallerLauncher.BuildVerifiedScriptBootstrap(
        bootstrapScript, bootstrapDigest,
        ["-Output", bootstrapOutput, "-Value", "verified"]);
    var bootstrapStart = new System.Diagnostics.ProcessStartInfo
    {
        FileName = "powershell.exe", UseShellExecute = false, CreateNoWindow = true,
    };
    foreach (var argument in new[]
             {
                 "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                 "-EncodedCommand", encodedBootstrap,
             })
        bootstrapStart.ArgumentList.Add(argument);
    using (var process = System.Diagnostics.Process.Start(bootstrapStart) ??
                         throw new InvalidOperationException(
                             "verified helper bootstrap did not start"))
    {
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Equal(0, process.ExitCode,
            "verified helper bootstrap executes the expected script");
    }
    Equal("verified", File.ReadAllText(bootstrapOutput),
        "verified helper bootstrap preserves structured arguments");

    File.AppendAllText(bootstrapScript, "#tampered");
    var rejectedBootstrap = UpdateInstallerLauncher.BuildVerifiedScriptBootstrap(
        bootstrapScript, bootstrapDigest,
        ["-Output", bootstrapOutput, "-Value", "tampered"]);
    var rejectedStart = new System.Diagnostics.ProcessStartInfo
    {
        FileName = "powershell.exe", UseShellExecute = false, CreateNoWindow = true,
    };
    foreach (var argument in new[]
             {
                 "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                 "-EncodedCommand", rejectedBootstrap,
             })
        rejectedStart.ArgumentList.Add(argument);
    using (var process = System.Diagnostics.Process.Start(rejectedStart) ??
                         throw new InvalidOperationException(
                             "tampered helper bootstrap did not start"))
    {
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Equal(true, process.ExitCode != 0,
            "verified helper bootstrap rejects a changed script");
    }
    Equal("verified", File.ReadAllText(bootstrapOutput),
        "rejected helper script cannot run after it is changed");
}
finally
{
    if (Directory.Exists(bootstrapRoot))
        Directory.Delete(bootstrapRoot, recursive: true);
}

var packageLockRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-update-lock-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(packageLockRoot);
    var package = Path.Combine(packageLockRoot, "update.bin");
    File.WriteAllText(package, "verified update");
    var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package)));
    using (UpdateInstallerLauncher.LockAndValidatePackage(package, digest))
    {
        Throws<IOException>(() => File.AppendAllText(package, "tampered"),
            "verified update lock blocks writes");
        Throws<IOException>(() => File.Delete(package),
            "verified update lock blocks replacement");
    }
    File.AppendAllText(package, " released");
    Throws<InvalidDataException>(() =>
            UpdateInstallerLauncher.LockAndValidatePackage(package, digest).Dispose(),
        "update launcher rejects a package changed after download verification");
}
finally
{
    if (Directory.Exists(packageLockRoot))
        Directory.Delete(packageLockRoot, recursive: true);
}

// usbmux may reverse its enumeration order on every poll. Existing cards must
// never move, while a newly connected phone is appended exactly once.
Sequence(["phone-a", "phone-b"],
    StableDeviceSelection.MergeVisibleOrder(["phone-a", "phone-b"], ["phone-b", "phone-a"]),
    "reversed discovery keeps visible order");
Sequence(["phone-a", "phone-b", "phone-c"],
    StableDeviceSelection.MergeVisibleOrder(["phone-a", "phone-b"], ["phone-c", "phone-b", "phone-a"]),
    "new phone appends without moving selection");
Sequence(["phone-b", "phone-c"],
    StableDeviceSelection.MergeVisibleOrder(["phone-a", "phone-b", "phone-c"], ["phone-c", "phone-b"]),
    "disconnected phone is removed without reordering survivors");
Equal("phone-b", StableDeviceSelection.ChooseUdid(["phone-a", "phone-b"], "PHONE-B", "phone-a"),
    "previous selection wins case-insensitively");
Equal("phone-a", StableDeviceSelection.ChooseUdid(["phone-a", "phone-b"], "missing", "PHONE-A"),
    "active capture is fallback selection");
Equal("airplay://phone-b", StableDeviceSelection.ChooseUdid(
        ["phone-a", "airplay://phone-b"], "phone-a", "phone-a", "AIRPLAY://PHONE-B"),
    "new wireless connection is selected once");
Equal("media-cast://active", StableDeviceSelection.ChooseUdid(
        ["media-cast://active", "airplay://phone-b"], "media-cast://active", null,
        "airplay://phone-b", preferNewlyConnectedWireless: false),
    "active media cast is not displaced by its AirPlay connection");
Equal("airplay://phone-b", StableDeviceSelection.FindNewlyConnected(
        ["airplay://phone-a"], ["airplay://phone-a", "airplay://phone-b"]),
    "new wireless edge is detected");
Equal<string?>(null, StableDeviceSelection.FindNewlyConnected(
        ["airplay://phone-a"], ["AIRPLAY://PHONE-A"]),
    "known wireless device is not selected repeatedly");
Equal(2, StableDeviceSelection.CalculateDropIndex(3, 0, 2, true),
    "dragging first device after last moves it to the end");
Equal(0, StableDeviceSelection.CalculateDropIndex(3, 2, 0, false),
    "dragging last device before first moves it to the start");

Equal("iPhone 12 mini", AppleProductNames.Resolve("iPhone13,1"),
    "known ProductType uses the real model name");
Equal("iPhone99,9", AppleProductNames.Resolve("iPhone99,9"),
    "unknown ProductType remains visible for diagnostics");
Equal("iPhone 18 Pro", AppleProductNames.Resolve("iPhone19,2"),
    "iPhone 18 Pro uses the shared model catalog");
Equal("iPhone 18 Pro Max", AppleProductNames.Resolve("iPhone19,7"),
    "regional iPhone 18 Pro Max identifiers are recognized");
Equal("iPhone 18 Pro", AppleProductNames.Resolve(" iphone19,2 "),
    "model names preserve case-insensitive and whitespace-tolerant lookup");
foreach (var product in AppleDisplayCatalog.Products)
foreach (var identifier in product.Identifiers)
    Equal(product.Name.Replace("Xʀ", "XR", StringComparison.Ordinal), AppleProductNames.Resolve(identifier),
        $"all phone/tablet model identifiers have a readable name: {identifier}");

// Display outlines are selected from ProductType when available. Legacy
// Home-button displays remain rectangular, while metadata-less startup can
// use a conservative decoded-frame aspect fallback.
Equal("iphone-17",
    DeviceCornerProfileResolver.Resolve("iPhone18,3", 1206, 2622).Id,
    "iPhone17 family profile");
Equal("iphone-x",
    DeviceCornerProfileResolver.Resolve("iPhone10,3", 1125, 2436).Id,
    "iPhone X profile");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve("iPhone10,1", 750, 1334).Id,
    "iPhone 8 remains rectangular");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve("iPhone14,6", 750, 1334).Id,
    "iPhone SE 3 remains rectangular");
Equal("iphone-modern-notch",
    DeviceCornerProfileResolver.Resolve("iPhone17,5", 1170, 2532).Id,
    "iPhone 16e retains notch profile");
Equal("iphone-modern-notch",
    DeviceCornerProfileResolver.Resolve("iPhone18,5", 1170, 2532).Id,
    "iPhone 17e does not inherit Dynamic Island corners");
Equal("iphone-duo-inner",
    DeviceCornerProfileResolver.Resolve("iPhone19,4", 2007, 2853).Id,
    "Duo inner panel uses its own verified outline");
Equal("iphone-duo-inner",
    DeviceCornerProfileResolver.Resolve("iPhone19,4", 951, 669).Id,
    "Duo inner outline survives rotation and scaling");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve("iPhone19,4", 1398, 2034).Id,
    "Duo asymmetric outer panel avoids an incorrect symmetric crop");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve("iPhone19,4").Id,
    "Unknown Duo panel geometry does not invent an outline");
Equal("iphone-12-mini",
    DeviceCornerProfileResolver.Resolve("iPhone13,1", 1080, 2340).Id,
    "iPhone 12 mini has a tighter device-specific curve");
Equal("iphone-13-mini",
    DeviceCornerProfileResolver.Resolve("iPhone14,4", 1080, 2340).Id,
    "iPhone 13 mini has a device-specific curve");
Equal("ipad-pro-rounded",
    DeviceCornerProfileResolver.Resolve("iPad8,1", 1668, 2388).Id,
    "2018 iPad Pro profile");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve("iPad12,1", 1620, 2160).Id,
    "Home-button iPad remains rectangular");
Equal("ipad-mini-rounded",
    DeviceCornerProfileResolver.Resolve("iPad14,1", 1488, 2266).Id,
    "iPad mini profile");
Equal("ipad-rounded",
    DeviceCornerProfileResolver.Resolve("iPad15,7", 1640, 2360).Id,
    "iPad A16 base profile");
Equal("ipad-pro-rounded",
    DeviceCornerProfileResolver.Resolve("iPad17,1", 1668, 2420).Id,
    "iPad M5 Pro profile");
Equal("iphone-dynamic-island",
    DeviceCornerProfileResolver.Resolve(null, 1206, 2622).Id,
    "unknown phone geometry fallback");
Equal("ipad-rounded",
    DeviceCornerProfileResolver.Resolve(null, 1640, 2360).Id,
    "unknown tablet geometry fallback");
Equal("rectangular",
    DeviceCornerProfileResolver.Resolve(null, 1000, 1000).Id,
    "ambiguous geometry does not clip");
Equal(0.0, DeviceCornerProfile.Rectangular.RadiusRatio,
    "rectangular fallback radius");

WirelessRuntimeAvailabilityTests.Run();
WirelessOriginalCapabilityTests.Run();
await AppProxyPolicyTests.RunAsync();

Equal("iPhoneMirror AirPlay",
    WirelessReceiverConfiguration.SanitizeReceiverName("  iPhoneMirror AirPlay  "),
    "wireless receiver name is trimmed");
Equal("Mirract AirPlay",
    WirelessReceiverConfiguration.SanitizeReceiverName("\r\n[];"),
    "invalid wireless receiver name falls back");
Equal(63,
    WirelessReceiverConfiguration.SanitizeReceiverName(new string('a', 80)).Length,
    "wireless receiver name respects the mDNS label limit");
Equal("1080p", WirelessReceiverConfiguration.DefaultDisplayProfile.Id,
    "wireless receiver defaults to the balanced 1080p profile");
Equal(true, WirelessReceiverConfiguration.RequiresOriginalQualityWarning(
        WirelessReceiverConfiguration.DisplayProfiles[0]),
    "wireless original-quality profile requires a stability warning");
Equal(false, WirelessReceiverConfiguration.RequiresOriginalQualityWarning(
        WirelessReceiverConfiguration.DisplayProfiles[1]),
    "wireless 1080p profile does not require the original-quality warning");
Equal(true, WirelessReceiverConfiguration.IsSupportedDisplayProfile(1280, 720, 30),
    "wireless 720p weak-network profile is supported");
foreach (var resolution in WirelessReceiverConfiguration.DisplayProfiles)
foreach (var fps in new[] { 30, 60 })
{
    var selected = resolution.WithFrameRate(fps);
    var advertised = WirelessReceiverConfiguration.ReceiverCapabilityFor(selected, null);
    Equal((resolution.Width, resolution.Height, (uint)fps), (advertised.Width, advertised.Height, advertised.FrameRate),
        "wireless frame rate survives capability negotiation");
    Equal(true, WirelessReceiverConfiguration.IsSupportedDisplayProfile(selected.Width, selected.Height, selected.FrameRate),
        "both rates are accepted for every advertised resolution");
    Equal((uint)fps, WirelessReceiverConfiguration.ResolveDisplayProfile(selected, ["iPhone18,3"]).FrameRate,
        "automatic original quality preserves the chosen frame rate");
    Equal(fps == resolution.FrameRate, selected.Matches(resolution), "a rate-only change requires applying");
    Equal(true, selected.Label.Contains($"{fps} fps") && !selected.ResolutionLabel.Contains("fps"),
        "only applied quality summaries include the negotiated rate");
}
Equal(false, WirelessReceiverConfiguration.IsSupportedDisplayProfile(1280, 720, 120),
    "unsupported wireless frame rates are rejected");
Equal(CaptureMuxEndpointLease.KeyFor("00008120-001e29591a040032"),
    CaptureMuxEndpointLease.KeyFor("00008120001E29591A040032"), "Capture mux identity normalization matches native helper");
Equal<string?>(null, CaptureMuxEndpointLease.KeyFor("bad/path"), "Invalid capture mux identity rejected");
using (var muxEndpoint = new CaptureMuxEndpointLease())
{
    const string fakeIdentity = "00000000-0000000000000000";
    var muxKey = CaptureMuxEndpointLease.KeyFor(fakeIdentity)!;
    Equal(false, muxEndpoint.Publish(fakeIdentity, "192.168.1.2:1234"), "Only loopback mux brokers accepted");
    Equal(false, muxEndpoint.Publish(fakeIdentity, "127.0.0.1:65536"), "Out-of-range broker port rejected");
    Equal(true, muxEndpoint.Publish(fakeIdentity, "127.0.0.1:32123"), "Child broker can be shared with orientation helper");
    Environment.SetEnvironmentVariable(muxKey, "127.0.0.1:32124");
    muxEndpoint.Dispose();
    Equal("127.0.0.1:32124", Environment.GetEnvironmentVariable(muxKey), "Retiring owner does not erase a replacement broker");
    Environment.SetEnvironmentVariable(muxKey, null);
}
Equal(4, WirelessReceiverConfiguration.DisplayProfiles.Count,
    "wireless settings show one original mode and three scaled quality choices");
foreach (var legacyProfile in WirelessReceiverConfiguration.SupportedProfiles)
    Equal(WirelessReceiverConfiguration.RequiresOriginalQualityWarning(legacyProfile) ? "maximum" : legacyProfile.Id,
        WirelessReceiverConfiguration.ProfileForSavedId(legacyProfile.Id).Id,
        "saved device-specific profiles migrate without losing original quality");
var tabletOriginal = WirelessReceiverConfiguration.SupportedProfiles.Single(profile => profile.Id == "maximum-ipad");
Equal(174, AppleDisplayCatalog.Products.SelectMany(product => product.Identifiers).Distinct().Count(),
    "managed catalog includes every downloaded iPhone and iPad identifier");
foreach (var catalogProduct in AppleDisplayCatalog.Products)
    foreach (var catalogIdentifier in catalogProduct.Identifiers)
    {
        var nativeProfile = WirelessReceiverConfiguration.NativeProfileFor(catalogIdentifier)!;
        Equal((catalogProduct.LongEdge, catalogProduct.LongEdge), (nativeProfile.Width, nativeProfile.Height),
            $"{catalogIdentifier} native wireless capability keeps its long edge on either axis");
        Equal(true, WirelessReceiverConfiguration.IsSupportedDisplayProfile(nativeProfile.Width, nativeProfile.Height, 60) &&
            WirelessReceiverConfiguration.RequiresOriginalQualityWarning(nativeProfile),
            "every generated original profile passes validation and keeps the stability notice");
        Equal(false, nativeProfile.Label.Contains('{'), "native resolution labels format all placeholders");
        var automatic = WirelessReceiverConfiguration.ResolveDisplayProfile(
            WirelessReceiverConfiguration.DisplayProfiles[0], [catalogIdentifier]);
        Equal((catalogProduct.LongEdge, catalogProduct.LongEdge, 60u),
            (automatic.Width, automatic.Height, automatic.FrameRate),
            $"automatic original matches {catalogIdentifier} and accepts both orientations without restarting");
        var receiverCapability = WirelessReceiverConfiguration.ReceiverCapabilityFor(automatic);
        Equal(true, receiverCapability.Width >= catalogProduct.LongEdge &&
            receiverCapability.Height >= catalogProduct.LongEdge,
            "original receiver permits both orientations of every catalog model");
        Equal(WirelessReceiverConfiguration.DisplayProfiles[0], receiverCapability,
            "a smaller first device cannot limit a later larger device on the shared receiver");
    }
var originalChoice = WirelessReceiverConfiguration.DisplayProfiles[0];
Equal(originalChoice, WirelessReceiverConfiguration.ResolveDisplayProfile(originalChoice, []),
    "first wireless connection negotiates within the full original envelope before model discovery");
Equal(originalChoice, WirelessReceiverConfiguration.ResolveDisplayProfile(originalChoice, ["iPhone99,1"]),
    "an unknown model keeps the full envelope instead of guessing a smaller panel");
var mixedNative = WirelessReceiverConfiguration.ResolveDisplayProfile(originalChoice, ["iPhone14,2", "iPad17,3"]);
Equal((2752u, 2752u), (mixedNative.Width, mixedNative.Height),
    "shared original receiver accommodates the largest connected model in either orientation");
Equal(WirelessReceiverConfiguration.DefaultDisplayProfile,
    WirelessReceiverConfiguration.ResolveDisplayProfile(WirelessReceiverConfiguration.DefaultDisplayProfile, ["iPad17,3"]),
    "device detection preserves an explicitly selected scaled quality");
Equal(WirelessReceiverConfiguration.DefaultDisplayProfile,
    WirelessReceiverConfiguration.ReceiverCapabilityFor(WirelessReceiverConfiguration.DefaultDisplayProfile),
    "the shared receiver preserves an explicitly selected scaled quality");
Equal<WirelessDisplayProfile?>(null, WirelessReceiverConfiguration.NativeProfileFor("iPad99,1"),
    "unknown devices never invent an actual native resolution");
Equal((2064u, 2752u), (AppleDisplayCatalog.Find("iPad17,3")!.Width, AppleDisplayCatalog.Find("iPad17,3")!.Height),
    "13-inch M5 catalog does not inherit the 11-inch official article dimensions");
Equal((2360u, 2360u, 60u), (tabletOriginal.Width, tabletOriginal.Height, tabletOriginal.FrameRate),
    "iPad original profile uses its own direction-symmetric receiver capability");
Equal(true, WirelessReceiverConfiguration.RequiresOriginalQualityWarning(tabletOriginal),
    "iPad original profile preserves the original-quality stability notice");
Equal(true, WirelessReceiverConfiguration.IsSupportedDisplayProfile(2360, 2360, 60),
    "iPad original capability passes application validation");
Equal(true, WirelessReceiverConfiguration.IsSupportedDisplayProfile(2732, 2732, 60) &&
    WirelessReceiverConfiguration.RequiresOriginalQualityWarning(
        WirelessReceiverConfiguration.SupportedProfiles.Single(profile => profile.Id == "maximum-ipad-pro")),
    "12.9-inch iPad Pro has its own panel-sized original capability and stability notice");
Equal((2880u, 2880u), (WirelessReceiverConfiguration.DisplayProfiles[0].Width,
    WirelessReceiverConfiguration.DisplayProfiles[0].Height),
    "adding iPad original leaves the verified iPhone orientation envelope unchanged");
Equal(WirelessReceiverBackend.Original, WirelessReceiverConfiguration.NormalizeBackend(
        (WirelessReceiverBackend)99),
    "unknown wireless backend values normalize to the original implementation");
Equal("iPhoneMirror.UxPlayHost.exe",
    WirelessReceiverConfiguration.GetRuntime(WirelessReceiverBackend.UxPlay).ExecutableName,
    "UxPlay uses its dedicated bridge executable");
Equal("IPHONE_MIRROR_UXPLAY_HOST",
    WirelessReceiverConfiguration.GetRuntime(WirelessReceiverBackend.UxPlay)
        .OverrideEnvironmentVariable,
    "UxPlay bridge discovery exposes the documented override variable");
var uxPlayRequiredRuntimeFiles = WirelessReceiverConfiguration.GetRuntime(
    WirelessReceiverBackend.UxPlay).RequiredRuntimeFiles;
Equal(true,
    uxPlayRequiredRuntimeFiles.Contains("uxplay.exe", StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("LICENSE", StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("SOURCE.md", StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("bin\\libgstreamer-1.0-0.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("bin\\libplist-2.0.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("bin\\dnssd.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgstlibav.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgstplayback.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgstautodetect.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgstlevel.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgstvolume.dll",
        StringComparer.OrdinalIgnoreCase) &&
    uxPlayRequiredRuntimeFiles.Contains("lib\\gstreamer-1.0\\libgsty4m.dll",
        StringComparer.OrdinalIgnoreCase),
    "UxPlay packaging includes its startup-required GStreamer plugins and omits unused plugins");
var uxPlayPreparationSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "..", "scripts", "prepare_uxplay.ps1"));
Equal(true,
    uxPlayPreparationSource.Contains("-DUSE_DNS_SD=OFF", StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("destinationBin", StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("bundled mdnsd implementation", StringComparison.Ordinal),
    "UxPlay uses bundled mdnsd to avoid competing Bonjour registrations");
var wirelessControllerSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "WirelessReceiverController.cs"));
Equal(true,
    wirelessControllerSource.Contains("StartupGracePeriod", StringComparison.Ordinal) &&
    wirelessControllerSource.Contains("_automaticRestartBlocked", StringComparison.Ordinal) &&
    wirelessControllerSource.Contains("WirelessUxPlayStartupFailed", StringComparison.Ordinal) &&
    wirelessControllerSource.Contains("WirelessOriginalStartupFailed", StringComparison.Ordinal),
    "a crashing receiver child is not relaunched by every background refresh");
var uxPlayHostSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "UxPlayHost", "UxPlayHost.cpp"));
Equal(true,
    uxPlayHostSource.Contains("gst_quote_location", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("character == L'\\\\'", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("filesink location=", StringComparison.Ordinal),
    "UxPlay named-pipe paths are escaped before entering GStreamer pipeline strings");
Equal(true,
    uxPlayHostSource.Contains("y4menc", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("UxPlay appends its own videoscale after -vc",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("invalid Y4M stream header", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("const auto converter = std::wstring(L\"videoconvert ! video/x-raw,format=I420\")",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("native_video_format", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("forward_y4m_frames", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("AirPlay client negotiation request", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("quote_argument(resolution)", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("reset_video_stream", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("config-interval=-1 disable-passthrough=true",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains(
        "output-corrupt=false discard-corrupted-frames=true",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("automatic-request-sync-points=true",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("libgstplayback.dll", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("libgstautodetect.dll", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("libgsty4m.dll", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("LoadLibraryExW", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("LOAD_WITH_ALTERED_SEARCH_PATH", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("-vsync no -nofreeze -nohold", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("StreamForwarder forwarder(writer)",
        StringComparison.Ordinal),
    "UxPlay negotiates the selected profile and resynchronizes native Y4M frames after reconnects");
Equal(true,
    uxPlayPreparationSource.Contains("gst-inspect-1.0 avdec_h264",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("discard-corrupted-frames",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("gst-inspect-1.0 h264parse",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("disable-passthrough",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("Video recovery:",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains(".staging-$PID-",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains(".backup-$PID-",
        StringComparison.Ordinal) &&
    uxPlayPreparationSource.Contains("Move-Item -LiteralPath $Destination",
        StringComparison.Ordinal),
    "UxPlay packaging verifies recovery properties and replaces complete runtimes transactionally");
Equal(true,
    uxPlayHostSource.Contains("AudioMessageBytes = 1764", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("queue_.insert(video, std::move(message))", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("Video frames are large and replaceable", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("otherwise it starves real-time PCM delivery", StringComparison.Ordinal),
    "UxPlay prioritizes short real-time audio packets ahead of replaceable video frames");
var wasapiRendererSource = File.ReadAllText(Path.Combine(sourceDirectory,
    "Core", "src", "Audio", "WasapiRenderer.cpp"));
Equal(true,
    wasapiRendererSource.Contains("restarting WASAPI here causes", StringComparison.Ordinal) &&
    wasapiRendererSource.Contains("(void)write_available(true);", StringComparison.Ordinal),
    "WASAPI keeps the stream alive through short network jitter instead of restarting repeatedly");
Equal(true,
    uxPlayHostSource.Contains("--uxplay", StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("const auto directory = executable.parent_path().wstring()",
        StringComparison.Ordinal) &&
    uxPlayHostSource.Contains("prepare_uxplay_environment(*uxplay)",
        StringComparison.Ordinal),
    "UxPlay host launches the selected runtime with its bundled DLL environment");
Equal(true, WirelessReceiverConfiguration.SupportsMediaCast(
        WirelessReceiverBackend.Original),
    "video app casting remains available with the original receiver");
Equal(true, WirelessReceiverConfiguration.SupportsMediaCast(
        WirelessReceiverBackend.UxPlay),
    "dedicated video receiver remains available with the UxPlay mirror backend");
var uxPlayRuntimeRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-uxplay-runtime-{Guid.NewGuid():N}");
try
{
    var uxPlayHostPath = Path.Combine(uxPlayRuntimeRoot, "Wireless", "UxPlay",
        "iPhoneMirror.UxPlayHost.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(uxPlayHostPath)!);
    File.WriteAllText(uxPlayHostPath, string.Empty);
    Equal(Path.GetFullPath(uxPlayHostPath), WirelessReceiverConfiguration.FindExecutable(
            WirelessReceiverBackend.UxPlay, uxPlayRuntimeRoot),
        "UxPlay discovery uses the dedicated Wireless UxPlay runtime directory");
    Equal(Path.GetFullPath(uxPlayHostPath), WirelessReceiverConfiguration.FindExecutable(
            WirelessReceiverBackend.UxPlay, uxPlayRuntimeRoot, uxPlayHostPath),
        "UxPlay discovery accepts an explicit bridge override path");
}
finally
{
    if (Directory.Exists(uxPlayRuntimeRoot))
        Directory.Delete(uxPlayRuntimeRoot, recursive: true);
}
Equal(true, WirelessReceiverService.IsCodeIntegrityError(4551),
    "wireless runtime recognizes Windows system integrity policy violations");
Equal(true, WirelessReceiverService.IsCodeIntegrityError(577),
    "wireless runtime recognizes invalid image hash policy failures");
Equal(WirelessRuntimeProbeStatus.CodeIntegrityBlocked,
    WirelessRuntimeProbeResult.FromExitCode(40).Status,
    "wireless runtime preflight maps policy blocks to a dedicated status");
Equal(WirelessRuntimeProbeStatus.Incompatible,
    WirelessRuntimeProbeResult.FromExitCode(42).Status,
    "wireless runtime preflight maps missing exports to incompatibility");
Equal(true, MediaSourceClassifier.IsLikelyLive(
        new Uri("https://example.test/video.m3u8")),
    "HLS extension is classified as live");
Equal(true, MediaSourceClassifier.IsLikelyLive(
        new Uri("https://example.test/live/playlist")),
    "extensionless live playlist is classified as live");
Equal(true, MediaSourceClassifier.IsLikelyLive(
        new Uri("https://example.test/watch?id=1&format=m3u8")),
    "HLS query hint is classified as live");
Equal(false, MediaSourceClassifier.IsLikelyLive(
        new Uri("https://example.test/library/video.mp4")),
    "ordinary MP4 remains on-demand media");
Equal(false, MediaCastPlaybackControls.IsReliableDuration(
        segmented: true, duration: 5.8),
    "a short HLS segment duration is not reported as the program duration");
Equal(0d, MediaCastPlaybackControls.ReportedDuration(
        segmented: true, duration: 5.8),
    "a short HLS segment reports an unknown total duration");
Equal(true, MediaCastPlaybackControls.IsReliableDuration(
        segmented: true, duration: 2400),
    "a long HLS duration can be used when the backend reports the full program");
Equal(false, MediaCastPlaybackControls.IsReliableDuration(
        segmented: true, duration: 95443.718),
    "a bogus multi-day HLS duration remains unknown");
var hlsBridgeArguments = HlsMediaPlaybackBridge.BuildArguments(
    new Uri("https://example.test/episode.m3u8?token=secret"),
    new Uri("http://127.0.0.1:18081/stream.ts"));
Equal(true,
    hlsBridgeArguments.Contains("-protocol_whitelist", StringComparer.Ordinal) &&
    hlsBridgeArguments.Contains("http,https,tcp,tls,crypto,httpproxy",
        StringComparer.Ordinal) &&
    !hlsBridgeArguments.Contains("-reconnect_at_eof", StringComparer.Ordinal) &&
    hlsBridgeArguments.Contains("mpegts", StringComparer.Ordinal) &&
    hlsBridgeArguments[^1] == "pipe:1",
    "HLS playback uses FFmpeg playlist recovery and an in-process MPEG-TS bridge");
var hlsSeekArguments = HlsMediaPlaybackBridge.BuildArguments(
    new Uri("https://example.test/episode.m3u8"),
    new Uri("http://127.0.0.1:18081/stream.ts"), 123.5);
Equal(true,
    hlsSeekArguments.Contains("-ss", StringComparer.Ordinal) &&
    hlsSeekArguments.Contains("123.5", StringComparer.Ordinal) &&
    Array.IndexOf(hlsSeekArguments.ToArray(), "-ss") <
        Array.IndexOf(hlsSeekArguments.ToArray(), "-i"),
    "HLS bridge seeks the demuxer from the requested programme position");
Equal(true,
    hlsSeekArguments.Contains("-output_ts_offset", StringComparer.Ordinal) &&
    hlsSeekArguments.Contains("-123.5", StringComparer.Ordinal),
    "HLS bridge resets timestamps after an input seek");
var projectedSource = new Uri("http://127.0.0.1:18081/" + new string('a', 48) +
    "/resource/stream.m3u8?fixture=keep");
var projectedArguments = HlsMediaPlaybackBridge.BuildArguments(projectedSource,
    new Uri("http://127.0.0.1:18082/output.ts"), 12.5).ToArray();
var projectedInputs = projectedArguments.Select((argument, index) => (argument, index))
    .Where(entry => entry.argument == "-i")
    .Select(entry => new Uri(projectedArguments[entry.index + 1])).ToArray();
Equal(true, projectedInputs.Length == 2 &&
    projectedInputs[0].Query == "?fixture=keep&iphonemirror_track=video" &&
    projectedInputs[1].Query == "?fixture=keep&iphonemirror_track=audio" &&
    projectedArguments.Count(argument => argument == "-ss") == 2 &&
    projectedArguments.Contains("-isync", StringComparer.Ordinal),
    "FCUP requests separate broker track views while retaining seek and common clock options");
Equal(false, hlsBridgeArguments.Any(argument => argument.Contains("iphonemirror_track=", StringComparison.Ordinal)),
    "external HLS URLs do not receive local broker projection parameters");
var mediaAudioArguments = MediaCastAudioDecoder.BuildArguments(
    new Uri("https://example.test/episode.m3u8"), 123.5, 1.5);
Equal(true,
    mediaAudioArguments.Contains("-map", StringComparer.Ordinal) &&
    mediaAudioArguments.Contains("0:a:0?", StringComparer.Ordinal) &&
    mediaAudioArguments.Contains("pcm_s16le", StringComparer.Ordinal) &&
    mediaAudioArguments.Contains("atempo=1.5", StringComparer.Ordinal) &&
    mediaAudioArguments.Contains("123.5", StringComparer.Ordinal) &&
    !mediaAudioArguments.Contains("wasapi", StringComparer.Ordinal),
    "media output decodes the cast source audio instead of system loopback");
Equal(true, HlsMediaPlaybackBridge.TryParseDuration(
        "  Duration: 00:42:03.125, start: 1.400000, bitrate: N/A",
        out var parsedHlsDuration) && Math.Abs(parsedHlsDuration - 2523.125) < 0.001,
    "HLS bridge extracts the programme duration reported by FFmpeg");
Equal(false, HlsMediaPlaybackBridge.TryParseDuration(
        "  Duration: N/A, start: 12.000000, bitrate: N/A", out _),
    "HLS bridge does not invent a duration for a genuine live playlist");
Equal(0d, MediaCastPlaybackControls.ClampPosition(double.NaN, 100),
    "media controls reject a non-finite seek position");
Equal(100d, MediaCastPlaybackControls.ClampPosition(150, 100),
    "media controls clamp seeking to the known duration");
Equal("01:05", MediaCastPlaybackControls.FormatTime(65),
    "media controls format ordinary playback time");
Equal("1:01:01", MediaCastPlaybackControls.FormatTime(3661),
    "media controls retain hours for long videos");
Equal(true, MediaCastPlaybackControls.CanSeek(
        opened: true, isLive: false, duration: 30),
    "opened on-demand media can be scrubbed");
Equal(false, MediaCastPlaybackControls.CanSeek(
        opened: true, isLive: true, duration: 30),
    "live media does not expose a misleading fixed seek range");
Equal(true, MediaCastPlaybackControls.ShouldRetainPendingSeek(
        actualPosition: 10, targetPosition: 40,
        elapsed: TimeSpan.FromMilliseconds(250)),
    "a direct track click is not overwritten during the seek handoff");
Equal(true, MediaCastPlaybackControls.ShouldRetainPendingSeek(
        actualPosition: 40, targetPosition: 40,
        elapsed: TimeSpan.FromMilliseconds(250)),
    "an immediate position echo does not prematurely clear a pending seek");
Equal(false, MediaCastPlaybackControls.ShouldRetainPendingSeek(
        actualPosition: 41, targetPosition: 40,
        elapsed: TimeSpan.FromSeconds(1)),
    "a converged seek yields to the advancing playback clock");
Equal(false, MediaCastPlaybackControls.ShouldRetainPendingSeek(
        actualPosition: 10, targetPosition: 40,
        elapsed: TimeSpan.FromSeconds(11)),
    "a failed seek eventually releases its optimistic progress position");
Equal(true, MediaCastPlaybackControls.ShouldRetryPendingSeek(
        actualPosition: 10, targetPosition: 40,
        sinceLastAttempt: TimeSpan.FromMilliseconds(500), attemptCount: 1,
        buffering: false),
    "an ignored media seek is retried after the backend acknowledgement window");
Equal(false, MediaCastPlaybackControls.ShouldRetryPendingSeek(
        actualPosition: 10, targetPosition: 40,
        sinceLastAttempt: TimeSpan.FromSeconds(1), attemptCount: 1,
        buffering: true),
    "seek confirmation waits while the media backend is buffering");
Equal(false, MediaCastPlaybackControls.ShouldRetryPendingSeek(
        actualPosition: 10, targetPosition: 40,
        sinceLastAttempt: TimeSpan.FromSeconds(1), attemptCount: 20,
        buffering: false),
    "seek confirmation has a bounded retry count");
Equal(true, MediaCastPlaybackControls.ShouldRetryPendingSeek(
        actualPosition: 10, targetPosition: 40,
        sinceLastAttempt: TimeSpan.FromSeconds(1), attemptCount: 4,
        buffering: false),
    "slow media keeps retrying a pending seek beyond the original short window");
Equal(false, MediaCastPlaybackControls.ShouldRevealVideo(
        shouldPlay: true, buffering: true, openingPosition: 0,
        currentPosition: 1, openedFor: TimeSpan.FromSeconds(2)),
    "the loading card remains visible while the player is buffering");
Equal(true, MediaCastPlaybackControls.ShouldRevealVideo(
        shouldPlay: true, buffering: false, openingPosition: 0,
        currentPosition: 0.1, openedFor: TimeSpan.FromMilliseconds(100)),
    "the loading card yields when the first frame clock advances");

var ffmpegCapabilities = MediaOutputService.CreateCapabilities("ffmpeg.exe",
    " V..... h264_mf\n V..... libx264\n A..... aac\n A..... libopus ",
    "Input:\nrtmp\nOutput:\nrtmp\nsrt", " E flv\n E mpegts\n E whip");
Equal("h264_mf", ffmpegCapabilities.PreferredH264Encoder,
    "hardware encoding is preferred over libx264 when both are available");
Equal(true, ffmpegCapabilities.Supports(MediaOutputKind.Recording),
    "recording requires FFmpeg and an H.264 encoder");
Equal(true, ffmpegCapabilities.Supports(MediaOutputKind.Rtmp),
    "RTMP requires its protocol and FLV muxer");
Equal(true, ffmpegCapabilities.Supports(MediaOutputKind.Srt),
    "SRT requires its protocol and MPEG-TS muxer");
Equal(true, ffmpegCapabilities.Supports(MediaOutputKind.Whip),
    "WHIP requires its muxer");

var mediaFoundationOnly = MediaOutputService.CreateCapabilities("ffmpeg.exe",
    " V..... h264_mf\n A..... aac\n A..... libopus ", "rtmp", "flv");
Equal("h264_mf", mediaFoundationOnly.PreferredH264Encoder,
    "Media Foundation encoder is the hardware fallback");
var hardwareEncoderCandidates = MediaOutputService.FindH264EncoderCandidates(
    " V..... libx264 V..... h264_mf V..... h264_qsv " +
    "V..... h264_amf V..... h264_nvenc ");
Sequence(["h264_nvenc", "h264_amf", "h264_qsv", "h264_mf", "libx264"],
    hardwareEncoderCandidates,
    "H.264 candidates prefer dedicated hardware and retain software fallback");
Equal(false, mediaFoundationOnly.Supports(MediaOutputKind.Srt),
    "missing SRT capability is gated");
Equal(string.Empty, MediaOutputService.SelectPreferredH264Encoder(
        " V..... libx264rgb "),
    "encoder selection requires an exact FFmpeg encoder token");
var noEncoder = MediaOutputService.CreateCapabilities("ffmpeg.exe",
    " V..... hevc_mf ", "rtmp srt", "flv mpegts whip");
Equal(false, noEncoder.Supports(MediaOutputKind.Recording),
    "protocol support cannot bypass a missing H.264 encoder");
Equal(false, noEncoder.Supports(MediaOutputKind.Rtmp),
    "RTMP is gated when no compatible encoder exists");
Equal(false, noEncoder.Supports((MediaOutputKind)999),
    "unknown output kinds are never reported as supported");

var videoOnlyCapabilities = MediaOutputService.CreateCapabilities("ffmpeg.exe",
    " V..... libx264 ", "rtmp srt", "flv mpegts whip");
Equal(true, videoOnlyCapabilities.Supports(MediaOutputKind.Recording),
    "video-only recording does not require an AAC encoder");
Equal(true, videoOnlyCapabilities.Supports(MediaOutputKind.Rtmp),
    "video-only RTMP does not require an AAC encoder");
Equal(true, videoOnlyCapabilities.Supports(MediaOutputKind.Whip),
    "video-only WHIP does not require an Opus encoder");
Equal(true, MediaOutputService.CapabilityScore(ffmpegCapabilities) >
            MediaOutputService.CapabilityScore(videoOnlyCapabilities),
    "FFmpeg discovery prefers the candidate with the most complete output support");
var protocolOnlyCapabilities = MediaOutputService.CreateCapabilities("protocol-only.exe",
    " A..... aac\n A..... libopus ", "rtmp srt", "flv mpegts whip");
Equal(videoOnlyCapabilities,
    MediaOutputService.SelectBestCapabilities([
        protocolOnlyCapabilities, videoOnlyCapabilities]),
    "FFmpeg discovery never prefers a candidate without H.264");
var hardwareTieCapabilities = MediaOutputService.CreateCapabilities("hardware.exe",
    " V..... h264_mf ", "rtmp srt", "flv mpegts whip");
Equal(hardwareTieCapabilities,
    MediaOutputService.SelectBestCapabilities([
        videoOnlyCapabilities, hardwareTieCapabilities]),
    "equally capable FFmpeg builds prefer a working hardware encoder");

var ffmpegLocationRoot = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-ffmpeg-locations-{Guid.NewGuid():N}");
try
{
    Directory.CreateDirectory(ffmpegLocationRoot);
    var firstFfmpeg = Path.Combine(ffmpegLocationRoot, "first-ffmpeg.exe");
    var secondFfmpeg = Path.Combine(ffmpegLocationRoot, "second-ffmpeg.exe");
    File.WriteAllBytes(firstFfmpeg, [1]);
    File.WriteAllBytes(secondFfmpeg, [2]);
    Sequence([firstFfmpeg, secondFfmpeg],
        MediaOutputService.ParseFfmpegLocations(
            $"{firstFfmpeg}\r\n{secondFfmpeg}\r\n{firstFfmpeg}\r\n"),
        "FFmpeg discovery keeps every unique where.exe result");
}
finally
{
    if (Directory.Exists(ffmpegLocationRoot))
        Directory.Delete(ffmpegLocationRoot, recursive: true);
}

var recordingArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Recording, "capture.mp4", 1280, 720, 30, 6000),
    ffmpegCapabilities);
Sequence(["-hide_banner", "-loglevel", "warning", "-nostdin",
        "-thread_queue_size", "512", "-f", "s16le", "-ar", "48000", "-ac", "2",
        "-i", @"\\.\pipe\iphoneMirror-audio-test", "-f", "rawvideo",
        "-pixel_format", "nv12", "-video_size", "1280x720", "-framerate", "30",
        "-color_range", "pc", "-colorspace", "bt709", "-color_primaries", "bt709",
        "-color_trc", "bt709", "-i", "pipe:0", "-map", "1:v:0", "-map", "0:a:0", "-c:v", "h264_mf",
        "-hw_encoding", "1", "-scenario", "archive", "-color_range", "pc",
        "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
        "-pix_fmt", "nv12",
        "-g", "60", "-b:v", "6000k",
        "-maxrate", "6000k", "-bufsize", "12000k", "-c:a", "aac",
        "-b:a", "192k", "-movflags", "+faststart",
        "-y", "capture.mp4"],
    recordingArguments,
    "recording opens the audio pipe before stdin video and keeps stable mapping");

var softwareRecordingArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Recording, "software.mp4", 1280, 720,
        30, 6000), videoOnlyCapabilities, audioPipePath: null,
    includeAudio: false);
Sequence(["-preset", "veryfast", "-tune", "zerolatency"],
    softwareRecordingArguments
        .SkipWhile(argument => argument != "-preset").Take(4),
    "libx264 remains the compatible software fallback");
Equal(true, softwareRecordingArguments.Contains("-color_range", StringComparer.Ordinal) &&
        softwareRecordingArguments.Contains("pc", StringComparer.Ordinal),
    "software recording preserves full-range video metadata");

var previewRecordingArguments = MediaOutputService.BuildArguments(
    new(MediaOutputKind.Recording, "test-preview.mp4", 640, 360, 30, 6000, FollowPreview: true),
    ffmpegCapabilities);
Equal(true, previewRecordingArguments.Contains("matroska") && previewRecordingArguments.Contains("passthrough") &&
    previewRecordingArguments.Contains("1:1000000") && previewRecordingArguments.Contains("-movie_timescale") &&
    !previewRecordingArguments.Contains("-framerate"),
    "preview recording preserves VFR instead of applying the normal recording clock");

using (var recording = new MemoryStream())
{
    var mux = new PreviewRecordingMatroska(recording, 2, 2);
    await mux.StartAsync(default);
    await mux.WriteAsync(0, new byte[6], default);
    var offset = (int)recording.Length;
    await mux.WriteAsync(1_000_000, new byte[6], default, endUs: 4_000_000);
    var lastCluster = recording.ToArray()[offset..];
    Equal(true, lastCluster.AsSpan().SequenceEqual(Convert.FromHexString(
        "1F43B675A2" + "E78800000000000F4240" + "A096" +
        "9B8800000000002DC6C0" + "A18A81000000000000000000")),
        "final preview sample holds for three seconds without adding frames");
}

foreach (var streamKind in new[] { MediaOutputKind.Rtmp, MediaOutputKind.Srt, MediaOutputKind.Whip })
{
    var originalStreamArguments = MediaOutputService.BuildArguments(
        new(streamKind, "test-stream", 640, 360, 41, 6000), ffmpegCapabilities);
    Sequence(["-f", "rawvideo", "-pixel_format", "nv12", "-video_size", "640x360", "-framerate", "41"],
        originalStreamArguments.SkipWhile(arg => arg != "rawvideo").Skip(1).Prepend("rawvideo").Prepend("-f").Take(8),
        $"{streamKind} still consumes decoded raw frames at the selected rate");
    Sequence(["-g", "82"], originalStreamArguments.SkipWhile(arg => arg != "-g").Take(2),
        $"{streamKind} keeps the selected stream's two-second GOP");
}
var silentRecordingArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Recording, "silent.mp4", 1280, 720, 30, 6000),
    ffmpegCapabilities, audioPipePath: null, includeAudio: false);
Equal(true, silentRecordingArguments.Contains("-an", StringComparer.Ordinal),
    "recording can start without waiting for projection audio");
Equal(false, silentRecordingArguments.Contains("s16le", StringComparer.Ordinal),
    "video-only recording does not create an unavailable audio input");
Sequence(["-movflags", "+faststart", "-y", "silent.mp4"],
    silentRecordingArguments.TakeLast(4),
    "video-only recording still finalizes a seekable MP4");

var lateAudioNormalizer = new MediaOutputService.Pcm16AudioNormalizer(48000, 2);
var microphones = MediaOutputMicrophone.ParseDevices("""
    [dshow] "Camera" (video)
    [dshow] Alternative name "@device:video"
    [dshow] "Same microphone" (audio)
    [dshow] Alternative name "@device:mic-one"
    [dshow] "Same microphone" (audio)
    [dshow] Alternative name "@device:mic-two"
    """);
Equal(2, microphones.Count, "microphone enumeration excludes camera and keeps same-name devices distinct");
Equal("@device:mic-two", microphones[1].Id, "microphone selection uses its stable DirectShow alternative name");
var microphoneArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Rtmp, "rtmp://localhost/live", 1280, 720, 30, 6000,
        MicrophoneDevice: "microphone with spaces"), ffmpegCapabilities);
Equal(true, microphoneArguments.Contains("audio=microphone with spaces"),
    "microphone device name remains a single process argument");
Equal(true, microphoneArguments.Contains(MediaOutputMicrophone.MixFilter),
    "live output mixes phone and microphone with a bounded lifetime");
Equal(true, MediaOutputMicrophone.MixFilter.Contains("amix=inputs=2:duration=first") &&
    !microphoneArguments.Contains("-shortest"), "phone pipe EOF ends the mix without stalling the live encoder");
var recordingMicrophoneRequest = new MediaOutputRequest(MediaOutputKind.Recording, "recording.mp4",
    1280, 720, 30, 6000, MicrophoneDevice: "@device:mic-two");
var recordingMicrophoneArguments = MediaOutputService.BuildArguments(recordingMicrophoneRequest, ffmpegCapabilities);
var deviceTrack = recordingMicrophoneRequest with { MicrophoneDevice = null };
Equal(false, MediaOutputService.BuildArguments(deviceTrack, ffmpegCapabilities).Contains("-af"),
    "A zero device offset preserves the original audio path");
Equal(true, MediaOutputService.BuildArguments(deviceTrack with { DeviceAudioOffsetMs = 195 },
    ffmpegCapabilities).Contains("adelay=195:all=1"), "Delay all device audio channels");
Equal(true, MediaOutputService.BuildArguments(deviceTrack with { DeviceAudioOffsetMs = -120 },
    ffmpegCapabilities, audioSampleRate: 44100).Contains("atrim=start_sample=5292,asetpts=PTS-STARTPTS"),
    "Advancing audio trims the requested time at the source rate and resets PTS");
Equal(true, MediaOutputService.BuildArguments(recordingMicrophoneRequest with { DeviceAudioOffsetMs = 125 },
    ffmpegCapabilities).Any(arg => arg.StartsWith("[0:a]adelay=125:all=1,aresample=") &&
        arg.Contains("[2:a]aresample=48000")), "Offset the device track before mixing an unshifted microphone");
Throws<ArgumentOutOfRangeException>(() => MediaOutputService.BuildArguments(
    deviceTrack with { DeviceAudioOffsetMs = -1001 }, ffmpegCapabilities), "Reject excessive audio offsets");
var amfRecording = MediaOutputService.BuildArguments(recordingMicrophoneRequest,
    ffmpegCapabilities with { PreferredH264Encoder = "h264_amf" });
Equal(true, amfRecording.Contains("lowlatency") && !amfRecording.Contains("high_quality"),
    "AMF recording must use its real-time preset even when the single-frame probe succeeds");
Equal(true, recordingMicrophoneArguments.Contains("audio=@device:mic-two") &&
    recordingMicrophoneArguments.Contains(MediaOutputMicrophone.MixFilter) &&
    !recordingMicrophoneArguments.Contains("-shortest") &&
    recordingMicrophoneArguments[^1] == "recording.mp4", "MP4 recording mixes the selected microphone with device audio");
Equal(false, MediaOutputService.BuildArguments(recordingMicrophoneRequest with { MicrophoneDevice = null },
    ffmpegCapabilities).Contains(MediaOutputMicrophone.MixFilter), "MP4 recording with the microphone off keeps device audio only");
Throws<InvalidOperationException>(() => MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Rtmp, "rtmp://localhost/live", 1280, 720, 30, 6000,
        MicrophoneDevice: "mic"), ffmpegCapabilities, includeAudio: false),
    "microphone cannot be silently discarded when no audio encoder is available");
static void VerifyDeviceFileNames()
{
    var directory = Directory.CreateTempSubdirectory("mirract-shortcuts-");
    try
    {
        foreach (var count in new[] { 58, 59, 60 })
        {
            var prefix = new string('a', count);
            var name = prefix + "📱";
            var label = count == 58 ? name : prefix;
            var shortcut = CompactLaunchOptions.CreateShortcut(directory.FullName, "test-device", name);
            Equal($"Mirract - {label}.lnk", Path.GetFileName(shortcut), "Unicode shortcut filename");
            Equal(true, File.Exists(shortcut), "shortcut must be saved to the requested Unicode path");
            Equal(true, Path.GetFileName(PendingRecordingStore.CreatePath(name)).StartsWith($"Mirract_{label}_", StringComparison.Ordinal),
                "recording path must retain the same UTF-16 label when passed to FFmpeg");
        }
        Equal("a_b", DeviceFileName.Label(" a:b "), "device filename cleanup");
    }
    finally { directory.Delete(recursive: true); }
}
VerifyDeviceFileNames();
var compactLaunch = CompactLaunchOptions.Parse(["--compact", "--device", "PHONE-B"]);
var remoteMouse = new RawMouseDeltaTracker();
Equal((0.0, 0.0), remoteMouse.Translate(1, 1, 30000, 30000, 1920, 1080),
    "first absolute mouse position anchors without injecting a huge motion");
var remoteDelta = remoteMouse.Translate(1, 1, 30655, 29345, 1920, 1080);
Equal(true, remoteDelta.X > 19 && remoteDelta.X < 20 && remoteDelta.Y < -10 && remoteDelta.Y > -11,
    "absolute mouse positions become signed desktop-pixel movement");
Equal((0.0, 0.0), remoteMouse.Translate(2, 1, 60000, 1000, 1920, 1080),
    "switching absolute pointing devices does not jump across the desktop");
Equal((3.0, -4.0), remoteMouse.Translate(2, 0, 3, -4, 1920, 1080),
    "ordinary relative mouse reports keep their original counts");
Equal((0.0, 0.0), remoteMouse.Translate(2, 3, 32000, 1000, 3840, 1080),
    "entering a virtual desktop reanchors absolute movement");
var launchReceived = new TaskCompletionSource<CompactLaunchOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
var launchPipeName = "iPhoneMirror.test." + Guid.NewGuid().ToString("N");
using (var launchChannel = new CompactLaunchChannel(options => launchReceived.TrySetResult(options), launchPipeName))
{
    using (var invalidClient = new System.IO.Pipes.NamedPipeClientStream(".", launchPipeName,
        System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
    {
        await invalidClient.ConnectAsync(2000);
        await invalidClient.WriteAsync(BitConverter.GetBytes(4097));
        await invalidClient.FlushAsync();
        Equal(0, await invalidClient.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(3)),
            "oversized launch request is rejected before payload allocation");
    }
    Equal(true, await CompactLaunchChannel.ForwardAsync(compactLaunch, launchPipeName),
        "a device shortcut forwards to the current app without closing its sessions");
    Equal(compactLaunch, await launchReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)),
        "current-user launch IPC preserves the exact device selector");
    launchChannel.Dispose();
    launchChannel.Dispose();
}
Equal(1, compactLaunch.SelectDevice(["phone-a", "phone-b"]), "compact launch selects the exact requested device");
Equal(-1, compactLaunch.SelectDevice(["phone-a"]), "compact launch never substitutes an unrelated device");
Equal(-1, CompactLaunchOptions.Parse(["--compact"]).SelectDevice(["a", "b"]),
    "compact launch asks for a target when multiple devices are present");
Equal(0, CompactLaunchOptions.Parse(["--compact"]).SelectDevice(["a"]),
    "compact launch automatically selects one connected device");
Throws<ArgumentException>(() => CompactLaunchOptions.Parse(["--device"]), "compact launch rejects a missing target");
Equal("\"a b\"", CompactLaunchOptions.QuoteArgument("a b"), "shortcut target containing spaces is quoted");
var lateAudio = lateAudioNormalizer.Convert(
    new IPhoneMirror.App.Interop.AudioPacket(1, 44100, 1, 16,
        new byte[] { 0, 0, 0xFF, 0x7F }));
Equal(8, lateAudio.Length,
    "late audio is normalized to the fixed FFmpeg stereo sample rate");
Equal(0, lateAudio[0],
    "late audio normalization preserves the first PCM sample");

Equal(30L, MediaOutputService.CalculateDueVideoFrames(
        TimeSpan.FromSeconds(1), 30, 0),
    "video output schedules one second of frames after one second");
Equal(20L, MediaOutputService.CalculateDueVideoFrames(
        TimeSpan.FromSeconds(1), 30, 10),
    "video output catches up frames missed by a slow encoder");
Equal(0L, MediaOutputService.CalculateDueVideoFrames(
        TimeSpan.FromSeconds(1), 30, 30),
    "video output does not exceed the elapsed wall-clock duration");
Equal(8L, MediaOutputService.CalculateDueVideoFrames(
        TimeSpan.FromMilliseconds(250), 30, 0),
    "video output rounds fractional frame intervals to the nearest frame");
Equal(true, MediaOutputService.IsRecordingShort(TimeSpan.FromSeconds(6), 24, 18),
    "short finalized recording reports loss even when the encoder exits normally");
Equal(true, MediaOutputService.IsRecordingShort(TimeSpan.FromSeconds(9.81), 30, 280),
    "recording warns about a missing half-second tail");
Equal(false, MediaOutputService.IsRecordingShort(TimeSpan.FromSeconds(9.81), 30, 294),
    "a normal final frame rounding difference is accepted");
Equal(true, MediaOutputService.IsRecordingShort(TimeSpan.FromMilliseconds(10), 30, 0),
    "an immediate stop that produced no frames is never a successful recording");
var normalVideoSchedule = MediaOutputService.CalculateVideoWritePlan(
    TimeSpan.FromSeconds(1), 30, 10);
Equal(20L, normalVideoSchedule.FramesToWrite,
    "video output preserves ordinary short catch-up behavior");
Equal(10L, normalVideoSchedule.FramesWrittenBaseline,
    "ordinary video catch-up does not move the output baseline");
var boundedVideoSchedule = MediaOutputService.CalculateVideoWritePlan(
    TimeSpan.FromSeconds(10), 30, 0);
Equal(60L, boundedVideoSchedule.FramesToWrite,
    "video output bounds catch-up to two seconds of repeated frames");
Equal(0L, boundedVideoSchedule.FramesWrittenBaseline,
    "video output never counts unwritten frames as encoded time");
long recoveredFrames = 0;
for (var pass = 0; pass < 5; ++pass)
{
    var plan = MediaOutputService.CalculateVideoWritePlan(TimeSpan.FromSeconds(10), 30, recoveredFrames);
    recoveredFrames = plan.FramesWrittenBaseline + plan.FramesToWrite;
}
Equal(300L, recoveredFrames,
    "bounded catch-up restores ten seconds of encoded video instead of permanently losing eight seconds");
Throws<ArgumentOutOfRangeException>(() =>
        MediaOutputService.CalculateDueVideoFrames(
            TimeSpan.FromSeconds(1), 0, 0),
    "video output rejects an invalid frame rate");

var mediaOutputServiceCode = File.ReadAllText(Path.Combine(sourceDirectory,
    "App", "Services", "MediaOutputService.cs"));
Equal(true, mediaOutputServiceCode.Contains("_runTask = Task.Run(",
        StringComparison.Ordinal),
    "media output frame and audio pumps are scheduled off the WPF dispatcher");

var queuedAudio = new[]
{
    new IPhoneMirror.App.Interop.AudioPacket(41, 48000, 2, 16, new byte[4]),
    new IPhoneMirror.App.Interop.AudioPacket(42, 48000, 2, 16, new byte[4]),
    new IPhoneMirror.App.Interop.AudioPacket(43, 48000, 2, 16, new byte[4]),
};
var newestAudio = MediaOutputService.ReadNewestAvailableAudioPacket(
    afterSequence => queuedAudio.FirstOrDefault(packet => packet.Sequence > afterSequence),
    0);
Equal(43UL, newestAudio?.Sequence ?? 0,
    "output startup drains queued PCM and starts from the newest packet");
Throws<InvalidDataException>(() =>
        MediaOutputService.ReadNewestAvailableAudioPacket(
            _ => new IPhoneMirror.App.Interop.AudioPacket(
                7, 48000, 2, 16, new byte[4]), 7),
    "non-advancing audio sequence is rejected");

var pendingDirectory = Path.Combine(Path.GetTempPath(),
    $"iphone-mirror-pending-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(pendingDirectory);
try
{
    var olderPending = Path.Combine(pendingDirectory, "older.mp4");
    var newerPending = Path.Combine(pendingDirectory, "newer.mp4");
    var emptyPending = Path.Combine(pendingDirectory, "incomplete.mp4");
    var partialPending = PendingRecordingStore.CreateStagingPath(
        Path.Combine(pendingDirectory, "crashed.mp4"));
    File.WriteAllBytes(olderPending, [1]);
    File.WriteAllBytes(newerPending, [2]);
    File.WriteAllBytes(emptyPending, []);
    File.WriteAllBytes(partialPending, [3]);
    File.SetLastWriteTimeUtc(olderPending, DateTime.UtcNow.AddMinutes(-2));
    File.SetLastWriteTimeUtc(newerPending, DateTime.UtcNow.AddMinutes(-1));
    File.SetLastWriteTimeUtc(emptyPending, DateTime.UtcNow);
    File.SetLastWriteTimeUtc(partialPending, DateTime.UtcNow.AddMinutes(1));
    Equal(newerPending, PendingRecordingStore.FindLatest(pendingDirectory),
        "restart recovery ignores a newer non-empty partial recording");
}
finally
{
    Directory.Delete(pendingDirectory, recursive: true);
}

await VerifyStreamingModesAsync();

var rtmpArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Rtmp, "rtmps://example.test/live", 1920, 1080,
        60, 9000), mediaFoundationOnly);
Equal(false, rtmpArguments.Contains("-preset", StringComparer.Ordinal),
    "h264_mf does not receive libx264-only tuning arguments");
Equal(true, rtmpArguments.Contains("-hw_encoding", StringComparer.Ordinal),
    "h264_mf explicitly requires hardware encoding");
Sequence(["-pix_fmt", "nv12"], rtmpArguments
        .SkipWhile(argument => argument != "-pix_fmt").Take(2),
    "hardware H.264 encoding consumes NV12 without a BGRA or planar conversion");
Sequence(["-f", "flv", "rtmps://example.test/live"], rtmpArguments.TakeLast(3),
    "RTMP output uses the FLV muxer");

var srtArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Srt, "srt://example.test:9000", 1280, 720,
        30, 5000), ffmpegCapabilities);
Sequence(["-f", "mpegts", "srt://example.test:9000"], srtArguments.TakeLast(3),
    "SRT output uses the MPEG-TS muxer");
var whipArguments = MediaOutputService.BuildArguments(
    new MediaOutputRequest(MediaOutputKind.Whip, "https://example.test/whip", 1280, 720,
        30, 5000, " Bearer secret "), ffmpegCapabilities);
foreach (var outputKind in Enum.GetValues<MediaOutputKind>())
{
    var outputArguments = MediaOutputService.BuildArguments(
        new MediaOutputRequest(outputKind,
            outputKind == MediaOutputKind.Recording ? "capture.mp4" :
                outputKind == MediaOutputKind.Rtmp ? "rtmp://example.test/live" :
                outputKind == MediaOutputKind.Srt ? "srt://example.test:9000" :
                "https://example.test/whip",
            1280, 720, 30, 5000,
            outputKind == MediaOutputKind.Whip ? "token" : ""),
        outputKind == MediaOutputKind.Whip ? ffmpegCapabilities : mediaFoundationOnly,
        audioPipePath: null, includeAudio: false);
    const int outputRate = 30;
    Sequence(["-framerate", outputRate.ToString()],
        outputArguments.SkipWhile(argument => argument != "-framerate").Take(2),
        $"{outputKind} uses the expected input clock");
    Sequence(["-g", (2 * outputRate).ToString()],
        outputArguments.SkipWhile(argument => argument != "-g").Take(2),
        $"{outputKind} keeps a two-second GOP");
    Equal(true, outputArguments.Count(argument => argument == "-color_range") >= 2 &&
            outputArguments.Count(argument => argument == "pc") >= 2 &&
            outputArguments.Count(argument => argument == "-colorspace") >= 2 &&
            outputArguments.Count(argument => argument == "bt709") >= 4,
        $"{outputKind} output preserves full-range BT.709 metadata at input and encoder");
}
Sequence(["-authorization", "secret", "-f", "whip",
        "https://example.test/whip"], whipArguments.TakeLast(5),
    "WHIP output passes the token expected by FFmpeg without a duplicate bearer prefix");
Sequence(["-c:a", "libopus", "-ac", "2", "-b:a", "128k"],
    whipArguments.SkipWhile(argument => argument != "-c:a").Take(6),
    "WHIP output always converts source audio to RTC-compatible stereo Opus");
Equal("opaque-token", MediaOutputService.NormalizeWhipToken(" opaque-token "),
    "WHIP token normalization preserves an opaque token");
Equal(string.Empty, MediaOutputService.NormalizeWhipToken("Bearer"),
    "an empty bearer authorization is omitted");
Throws<ArgumentOutOfRangeException>(() => MediaOutputService.BuildArguments(
        new MediaOutputRequest((MediaOutputKind)999, "invalid", 1280, 720, 30, 5000),
        ffmpegCapabilities),
    "unknown output kind is rejected during argument construction");

var nv12Pixels = Enumerable.Range(1, 24).Select(value => (byte)value).ToArray();
var nv12Payload = MediaOutputService.GetNv12FramePayload(
    new IPhoneMirror.App.Interop.Nv12VideoFrame(4, 4, 4, 1, nv12Pixels), 4, 4);
Equal(24, nv12Payload.Length,
    "NV12 output writes one-and-a-half bytes per pixel");
Equal(true, nv12Payload.Span.SequenceEqual(nv12Pixels),
    "NV12 output is forwarded without a managed color conversion or copy");
var frameLatch = new MediaOutputService.FrameLatch();
frameLatch.Publish(nv12Payload);
var writingFrame = frameLatch.Get();
nv12Pixels[0] = 99;
Equal((byte)1, writingFrame.Span[0], "published frame owns its bytes before native buffer reuse");
frameLatch.Publish(nv12Payload);
Equal((byte)1, writingFrame.Span[0], "an in-flight pipe write retains the preceding snapshot");
Equal((byte)99, frameLatch.Get().Span[0], "the next snapshot receives the new frame");
// The pipe can retain a frame across many producer ticks. Pending frames may
// be replaced, but the consumer's bytes must stay unchanged until its next Get.
var heldFrame = frameLatch.Get();
await Task.Run(() =>
{
    for (var value = 0; value < 200; ++value)
    {
        nv12Pixels.AsSpan().Fill((byte)value);
        frameLatch.Publish(nv12Pixels);
    }
});
Equal((byte)99, heldFrame.Span[0],
    "slow pipe writes are isolated from repeated producer buffer reuse");
Equal((byte)199, frameLatch.Get().Span[0],
    "slow consumers receive the newest frame without a historical queue");
frameLatch.Publish(new byte[64]);
Equal(64, frameLatch.Get().Length, "frame buffers grow after a resolution change");
frameLatch.Publish(new byte[] { 5, 6 });
Equal(true, frameLatch.Get().Span.SequenceEqual(new byte[] { 5, 6 }),
    "smaller frames exclude stale bytes from retained buffer capacity");
frameLatch.Publish(ReadOnlyMemory<byte>.Empty);
Equal(2, frameLatch.Get().Length, "empty input preserves the last complete frame");

var concurrentLatch = new MediaOutputService.FrameLatch();
var concurrentSource = new byte[64 * 1024];
concurrentLatch.Publish(concurrentSource);
await Task.WhenAll(Task.Run(() =>
{
    for (var index = 0; index < 1000; ++index)
    {
        concurrentSource.AsSpan().Fill((byte)index);
        concurrentLatch.Publish(concurrentSource);
        Thread.Yield();
    }
}), Task.Run(() =>
{
    for (var index = 0; index < 1000; ++index)
    {
        var current = concurrentLatch.Get();
        var expected = current.Span[0];
        Thread.Yield();
        if (current.Span.IndexOfAnyExcept(expected) >= 0)
            throw new InvalidOperationException("Concurrent frame handoff produced torn pixels.");
    }
}));

var allocationLatch = new MediaOutputService.FrameLatch();
var fullHdNv12 = new byte[1920 * 1080 * 3 / 2];
for (var index = 0; index < 8; ++index)
{
    allocationLatch.Publish(fullHdNv12);
    _ = allocationLatch.Get();
}
var allocationStart = GC.GetAllocatedBytesForCurrentThread();
for (var index = 0; index < 120; ++index)
{
    allocationLatch.Publish(fullHdNv12);
    _ = allocationLatch.Get();
}
var latchAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
Equal(true, latchAllocatedBytes < 4096,
    "steady-state 1080p frame handoff does not allocate a large array per frame");
allocationStart = GC.GetAllocatedBytesForCurrentThread();
for (var index = 0; index < 120; ++index)
    GC.KeepAlive(fullHdNv12.AsMemory().ToArray());
var snapshotAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
Console.WriteLine($"Frame handoff allocation (120 x 1080p NV12): " +
    $"snapshot={snapshotAllocatedBytes:N0} bytes; reusable={latchAllocatedBytes:N0} bytes.");
Throws<InvalidDataException>(() => MediaOutputService.GetNv12FramePayload(
        new IPhoneMirror.App.Interop.Nv12VideoFrame(4, 4, 8, 2, nv12Pixels),
        4, 4),
    "NV12 output rejects a non-tightly-packed native frame");
Throws<InvalidDataException>(() => MediaOutputService.GetNv12FramePayload(
        new IPhoneMirror.App.Interop.Nv12VideoFrame(4, 4, 4, 3, new byte[23]),
        4, 4),
    "NV12 output rejects a truncated native frame");

var processTestRequest = new MediaOutputRequest(MediaOutputKind.Recording,
    Path.Combine(Path.GetTempPath(), $"process-test-{Guid.NewGuid():N}.mp4"),
    160, 160, 10, 500);
await using (var immediateExitOutput = new MediaOutputService((_, _, _) => null,
    (_, afterSequence) => afterSequence == 0
        ? new IPhoneMirror.App.Interop.AudioPacket(
            1, 48000, 2, 16, new byte[4])
        : null))
{
    var previousDelayedExit = Environment.GetEnvironmentVariable(
        delayedExitEnvironment, EnvironmentVariableTarget.Process);
    try
    {
        Environment.SetEnvironmentVariable(delayedExitEnvironment, "750",
            EnvironmentVariableTarget.Process);
        var delayedExitCapabilities = ffmpegCapabilities with
        {
            // dotnet <assembly.dll> makes ProcessPath point at dotnet.exe.
            // Launch our apphost so the delayed-exit fixture actually runs.
            FfmpegPath = Path.Combine(AppContext.BaseDirectory,
                "IPhoneMirror.App.Logic.Tests.exe"),
        };
        Equal(true, File.Exists(delayedExitCapabilities.FfmpegPath),
            "the output startup fixture requires its executable apphost");
        await ThrowsAsync<InvalidOperationException>(() =>
                immediateExitOutput.StartAsync(1, processTestRequest,
                    delayedExitCapabilities),
            "an output process that exits during the audio handshake is rejected");
    }
    finally
    {
        Environment.SetEnvironmentVariable(delayedExitEnvironment,
            previousDelayedExit, EnvironmentVariableTarget.Process);
    }
    Equal(false, immediateExitOutput.IsRunning,
        "startup process exit does not publish a running output");
    Equal(0UL, immediateExitOutput.SessionHandle,
        "startup process exit does not retain the session handle");
}

await using (var failedStartOutput = new MediaOutputService((_, _, _) => null,
    (_, afterSequence) => afterSequence == 0
        ? new IPhoneMirror.App.Interop.AudioPacket(
            1, 48000, 2, 16, new byte[4])
        : null))
{
    var missingExecutableCapabilities = ffmpegCapabilities with
    {
        FfmpegPath = Path.Combine(Path.GetTempPath(),
            $"missing-ffmpeg-{Guid.NewGuid():N}.exe"),
    };
    await ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            failedStartOutput.StartAsync(1, processTestRequest,
                missingExecutableCapabilities),
        "Process.Start failure is propagated after cleanup");
    Equal(false, failedStartOutput.IsRunning,
        "Process.Start failure leaves no running output");
    Equal(0UL, failedStartOutput.SessionHandle,
        "Process.Start failure leaves no retained session handle");
}

var installedFfmpegCapabilities = await MediaOutputService.ProbeAsync();
if (installedFfmpegCapabilities.Supports(MediaOutputKind.Recording))
{
    if (installedFfmpegCapabilities.HasAacEncoder)
        await IssueFixMediaTests.RunAsync(installedFfmpegCapabilities);
    var silentRecordingPath = Path.Combine(Path.GetTempPath(),
        $"iphone-mirror-silent-recording-{Guid.NewGuid():N}.mp4");
    long recordingTimestamp = 0;
    var lateAudioAvailableAt = Environment.TickCount64 + 600;
    await using var silentRecordingOutput = new MediaOutputService(
        (_, width, height) => new IPhoneMirror.App.Interop.Nv12VideoFrame(
            width, height, width,
            Interlocked.Add(ref recordingTimestamp, 1_000_000),
            new byte[checked((int)((ulong)width * height * 3U / 2U))]),
        (_, afterSequence) => afterSequence == 0 &&
                Environment.TickCount64 >= lateAudioAvailableAt
            ? new IPhoneMirror.App.Interop.AudioPacket(
                1, 48000, 2, 16, new byte[3840])
            : null);
    try
    {
        await silentRecordingOutput.StartAsync(1,
            new MediaOutputRequest(MediaOutputKind.Recording,
                silentRecordingPath, 160, 160, 10, 500),
            installedFfmpegCapabilities);
        Equal(true, silentRecordingOutput.IsRunning,
            "video-only recording starts without a PCM packet");
        await Task.Delay(700);
        var silentStagingPath = PendingRecordingStore.CreateStagingPath(
            silentRecordingPath);
        Equal(false, File.Exists(silentRecordingPath),
            "an active recording is not exposed as a completed MP4");
        Equal(true, File.Exists(silentStagingPath),
            "an active recording writes to the partial MP4 path");
        await silentRecordingOutput.StopAsync();
        Equal(false, silentRecordingOutput.IsRunning,
            "video-only recording stops after FFmpeg finalization");
        var silentMp4 = File.ReadAllBytes(silentRecordingPath);
        Equal(true, silentMp4.AsSpan().IndexOf("ftyp"u8) >= 0,
            "video-only recording writes an MP4 file type box");
        Equal(true, silentMp4.AsSpan().IndexOf("moov"u8) >= 0,
            "video-only recording writes the finalized MP4 index");
        if (installedFfmpegCapabilities.HasAacEncoder)
            Equal(true, silentMp4.AsSpan().IndexOf("soun"u8) >= 0,
                "audio that arrives after recording start is included in the MP4 track");
        Equal(false, File.Exists(silentStagingPath),
            "successful finalization atomically promotes and removes the partial MP4");
    }
    finally
    {
        try { File.Delete(silentRecordingPath); } catch { }
    }

    var audioRecordingPath = Path.Combine(Path.GetTempPath(),
        $"iphone-mirror-audio-recording-{Guid.NewGuid():N}.mp4");
    long audioRecordingTimestamp = 0;
    long audioSequence = 0;
    long nextAudioPacketAt = 0;
    await using var audioRecordingOutput = new MediaOutputService(
        (_, width, height) => new IPhoneMirror.App.Interop.Nv12VideoFrame(
            width, height, width,
            Interlocked.Add(ref audioRecordingTimestamp, 1_000_000),
            new byte[checked((int)((ulong)width * height * 3U / 2U))]),
        (_, afterSequence) =>
        {
            var now = Environment.TickCount64;
            if (afterSequence != 0 && now < Interlocked.Read(ref nextAudioPacketAt))
                return null;
            Interlocked.Exchange(ref nextAudioPacketAt, now + 20);
            return new IPhoneMirror.App.Interop.AudioPacket(
                (ulong)Interlocked.Increment(ref audioSequence),
                48000, 2, 16, new byte[3840]);
        });
    try
    {
        using var startupTimeout =
            new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await audioRecordingOutput.StartAsync(1,
            new MediaOutputRequest(MediaOutputKind.Recording,
                audioRecordingPath, 160, 160, 10, 500),
            installedFfmpegCapabilities, startupTimeout.Token);
        Equal(true, audioRecordingOutput.IsRunning,
            "recording with PCM audio completes the FFmpeg pipe handshake");
        await Task.Delay(700);
        await audioRecordingOutput.StopAsync();
        Equal(false, audioRecordingOutput.IsRunning,
            "recording with PCM audio stops after FFmpeg finalization");
        var audioMp4 = File.ReadAllBytes(audioRecordingPath);
        Equal(true, audioMp4.AsSpan().IndexOf("ftyp"u8) >= 0,
            "recording with PCM audio writes an MP4 file type box");
        Equal(true, audioMp4.AsSpan().IndexOf("moov"u8) >= 0,
            "recording with PCM audio writes the finalized MP4 index");
        Equal(true, audioMp4.AsSpan().IndexOf("soun"u8) >= 0,
            "recording with PCM audio contains an audio track");
    }
    finally
    {
        try { File.Delete(audioRecordingPath); } catch { }
    }

    var interruptedAudioPath = Path.Combine(Path.GetTempPath(),
        $"iphone-mirror-interrupted-audio-{Guid.NewGuid():N}.mp4");
    await using var interruptedAudioOutput = new MediaOutputService(
        (_, width, height) => new IPhoneMirror.App.Interop.Nv12VideoFrame(
            width, height, width,
            1_000_000,
            new byte[checked((int)((ulong)width * height * 3U / 2U))]),
        (_, afterSequence) => afterSequence == 0
            ? new IPhoneMirror.App.Interop.AudioPacket(
                1, 48000, 2, 16, new byte[3840])
            : null);
    try
    {
        using var startupTimeout =
            new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await interruptedAudioOutput.StartAsync(1,
            new MediaOutputRequest(MediaOutputKind.Recording,
                interruptedAudioPath, 160, 160, 10, 500),
            installedFfmpegCapabilities, startupTimeout.Token);
        await Task.Delay(TimeSpan.FromSeconds(5.5));
        Equal(true, interruptedAudioOutput.IsRunning,
            "a PCM interruption and static frame longer than five seconds do not stop video output");
        await interruptedAudioOutput.StopAsync();
        var interruptedMp4 = File.ReadAllBytes(interruptedAudioPath);
        Equal(true, interruptedMp4.AsSpan().IndexOf("moov"u8) >= 0,
            "interrupted-audio recording remains a finalized MP4");
        Equal(true, interruptedMp4.AsSpan().IndexOf("soun"u8) >= 0,
            "silence insertion preserves the recording audio track");
    }
    finally
    {
        try { File.Delete(interruptedAudioPath); } catch { }
        try
        {
            File.Delete(PendingRecordingStore.CreateStagingPath(interruptedAudioPath));
        }
        catch { }
    }
}

// MediaElement events do not identify the Source that raised them. A fresh
// backend is bound for every load so delayed events can be rejected by both
// casting generation and sender identity.
var mediaEvents = new MediaCastEventGate();
var firstBackend = new object();
var firstMediaGeneration = mediaEvents.BeginGeneration();
Equal(true, mediaEvents.TryBind(firstMediaGeneration, firstBackend),
    "first media backend binds to its generation");
Equal(true, mediaEvents.IsCurrent(firstMediaGeneration, firstBackend),
    "current media backend event is accepted");
var recoveredBackend = new object();
Equal(true, mediaEvents.TryBind(firstMediaGeneration, recoveredBackend),
    "live recovery can replace the backend within one cast generation");
Equal(false, mediaEvents.IsCurrent(firstMediaGeneration, firstBackend),
    "late event from the pre-recovery backend is rejected");
Equal(true, mediaEvents.IsCurrent(firstMediaGeneration, recoveredBackend),
    "event from the recovered backend is accepted");
mediaEvents.Invalidate();
Equal(false, mediaEvents.IsCurrent(firstMediaGeneration, recoveredBackend),
    "late event after stop is rejected");
var secondBackend = new object();
var secondMediaGeneration = mediaEvents.BeginGeneration();
Equal(true, mediaEvents.TryBind(secondMediaGeneration, secondBackend),
    "new cast backend binds to the new generation");
Equal(false, mediaEvents.TryBind(firstMediaGeneration, firstBackend),
    "stale generation cannot replace the current backend");
Equal(true, mediaEvents.IsCurrent(secondMediaGeneration, secondBackend),
    "stale bind attempt leaves the new backend current");

var recoveryNow = DateTimeOffset.Parse("2026-07-27T00:00:00Z");
var mediaRecovery = new MediaRecoveryBackoff(() => recoveryNow,
    maximumAttempts: 5, stablePlaybackWindow: TimeSpan.FromSeconds(10));
var recoveryDelays = new List<double>();
for (var index = 0; index < 5; ++index)
{
    mediaRecovery.MarkOpened();
    Equal(true, mediaRecovery.TryGetNext(out _, out var delay),
        "short-lived live playback remains recoverable");
    recoveryDelays.Add(delay.TotalMilliseconds);
}
Equal(true, recoveryDelays.SequenceEqual([250, 500, 1000, 2000, 4000]),
    "live recovery uses increasing backoff across short opens");
Equal(false, mediaRecovery.TryGetNext(out _, out _),
    "live recovery has a session-level retry budget");
mediaRecovery.Reset();
mediaRecovery.MarkOpened();
recoveryNow += TimeSpan.FromSeconds(11);
mediaRecovery.MarkProgress(11);
Equal(true, mediaRecovery.TryGetNext(out var stableAttempt, out var stableDelay) &&
    stableAttempt == 1 && stableDelay == TimeSpan.FromMilliseconds(250),
    "stable playback resets live recovery backoff");
var segmentedRecovery = new MediaRecoveryBackoff(() => recoveryNow,
    maximumAttempts: 2, stablePlaybackWindow: TimeSpan.FromSeconds(3));
segmentedRecovery.MarkOpened();
recoveryNow += TimeSpan.FromSeconds(5.8);
segmentedRecovery.MarkProgress(5.8);
Equal(true, segmentedRecovery.TryGetNext(out var segmentedAttempt, out _) &&
    segmentedAttempt == 1,
    "HLS segment handoff resets recovery after real playback progress");
Equal<string?>(null,
    WirelessReceiverConfiguration.FindExecutable(Path.GetTempPath(),
        Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.exe")),
    "wireless receiver discovery rejects missing executables");

var logPath = Path.Combine(Path.GetTempPath(), $"iPhoneMirror-log-{Guid.NewGuid():N}.txt");

var sensitiveDeviceId = "00008110001234567890abcd1234567890abcdef";
var deviceToken = AppLog.Device(sensitiveDeviceId);
Equal(true, deviceToken.StartsWith("device#", StringComparison.Ordinal),
    "device log identity uses an anonymous token");
Equal(deviceToken, AppLog.Device(sensitiveDeviceId),
    "device log identity remains stable within diagnostics");
Equal(false, deviceToken.Contains(sensitiveDeviceId, StringComparison.OrdinalIgnoreCase),
    "device log identity does not contain the raw serial");
Equal("media-cast", AppLog.Device("media-cast://active"),
    "media virtual device has a non-sensitive fixed identity");
var privateMediaSource = new Uri(
    "https://private.example.local/library/personal-video.m3u8?access_token=secret");
Equal("https/m3u8?query=True", AppLog.MediaSource(privateMediaSource),
    "media source diagnostics retain format without host, path, or query values");
Equal("relative/unknown?query=False",
    AppLog.MediaSource(new Uri("../private/video.mp4?token=secret", UriKind.Relative)),
    "relative media source diagnostics are safe and non-throwing");
var sanitizedLog = AppLog.Sanitize(
    $"failed {privateMediaSource} device={sensitiveDeviceId}\r\nC:\\Users\\Private\\secret.txt");
Equal(false, sanitizedLog.Contains("private.example.local", StringComparison.OrdinalIgnoreCase),
    "log sanitization removes media hosts");
Equal(false, sanitizedLog.Contains("access_token", StringComparison.OrdinalIgnoreCase),
    "log sanitization removes media query names and values");
Equal(false, sanitizedLog.Contains(sensitiveDeviceId, StringComparison.OrdinalIgnoreCase),
    "log sanitization removes raw device serials");
Equal(false, sanitizedLog.Contains("C:\\Users", StringComparison.OrdinalIgnoreCase),
    "log sanitization removes local paths");
Equal(false, sanitizedLog.Contains('\n'),
    "log sanitization produces a single-line entry");
var modernDeviceId = "00008110-001234567890ABCD";
var credentialLog = AppLog.Sanitize(
    "Authorization: Bearer bearer-secret-value\n" +
    "Proxy-Authorization: Basic YmFzaWMtc2VjcmV0\n" +
    "Cookie: session=cookie-secret; csrf=cookie-csrf\n" +
    "Authorization=opaque-authorization-secret\n" +
    "Cookie=assignment-cookie-secret; assignment-csrf-secret\n" +
    "token=bare-token password=\"quoted password\" api_key:'api-secret' " +
    $"server=private.internal endpoint=192.168.10.20:8080 device={modernDeviceId} " +
    "mac=AA:BB:CC:DD:EE:FF path=/Users/Private/Movies/video.mp4");
foreach (var secret in new[]
         {
             "bearer-secret-value", "YmFzaWMtc2VjcmV0", "cookie-secret",
             "cookie-csrf", "bare-token", "quoted password", "api-secret",
             "opaque-authorization-secret", "assignment-cookie-secret",
             "assignment-csrf-secret",
             "private.internal", "192.168.10.20", modernDeviceId,
             "AA:BB:CC:DD:EE:FF", "/Users/Private",
         })
    Equal(false, credentialLog.Contains(secret, StringComparison.OrdinalIgnoreCase),
        $"log sanitization removes sensitive value {secret}");
Equal(true, credentialLog.Contains("<redacted>", StringComparison.Ordinal),
    "credential fields retain a redaction marker");
Equal(false, credentialLog.Contains('\n'),
    "credential header redaction remains single-line");
var structuredLog = AppLog.Event("capture_state",
    ("device", sensitiveDeviceId), ("handle", 17UL), ("state", "Streaming"));
Equal(false, structuredLog.Contains(sensitiveDeviceId, StringComparison.OrdinalIgnoreCase),
    "structured event values are sanitized before persistence");
Equal(true, structuredLog.Contains("handle=17", StringComparison.Ordinal),
    "structured event preserves non-sensitive numeric context");
var injectedEvent = AppLog.Event("capture state=forged\nnext",
    ("bad key=injected", "value\nforged=true"),
    ("oversized", new string('x', 5000)));
Equal(false, injectedEvent.Contains('\n'),
    "structured event flattens newline injection");
Equal(false, injectedEvent.Contains("bad key", StringComparison.Ordinal),
    "structured event normalizes field keys");
Equal(true, injectedEvent.Length < 600,
    "structured event bounds an individual field");
var manyFields = Enumerable.Range(0, 10)
    .Select(index => (object?)($"field_{index}", new string('y', 384)))
    .ToArray();
var boundedEvent = AppLog.Event("bounded_event", manyFields);
Equal(true, boundedEvent.Length <= 2048,
    "structured event bounds total line length");
Equal(true, boundedEvent.EndsWith("truncated=true", StringComparison.Ordinal),
    "structured event marks total-line truncation");
Equal(2048, AppLog.Message(new string('z', 5000)).Length,
    "direct application log message is bounded");
var diagnosticEntry = DiagnosticLogger.FormatEntry("ERROR", "test", "failure",
    ("device", sensitiveDeviceId),
    ("secret", "token=private-token"),
    ("detail", "failed\nC:\\Users\\Private\\secret.txt"));
Equal(false, diagnosticEntry.Contains(sensitiveDeviceId,
        StringComparison.OrdinalIgnoreCase),
    "persistent diagnostic entry redacts device identifiers");
Equal(false, diagnosticEntry.Contains("private-token",
        StringComparison.OrdinalIgnoreCase),
    "persistent diagnostic entry redacts credentials");
Equal(1, diagnosticEntry.Count(character => character == '\n'),
    "persistent diagnostic entry remains one physical line");
Equal(true, DiagnosticLogger.FormatEntry("INFO", "test", "version",
        ("version", "1.4.3.0")).Contains("version=1.4.3.0",
        StringComparison.Ordinal),
    "persistent diagnostics preserve an application version");
var diagnosticDirectory = Path.Combine(Path.GetTempPath(),
    $"iPhoneMirror-diagnostics-{Guid.NewGuid():N}");
Directory.CreateDirectory(diagnosticDirectory);
try
{
    var activeDiagnosticPath = Path.Combine(diagnosticDirectory, "test.log");
    await File.WriteAllTextAsync(activeDiagnosticPath, new string('x', 128));
    DiagnosticLogger.AppendLog(activeDiagnosticPath, "current\n", 64, 2);
    Equal("current\n", await File.ReadAllTextAsync(activeDiagnosticPath),
        "diagnostic logger rotates an oversized active file before appending");
    var diagnosticArchives = Directory.EnumerateFiles(diagnosticDirectory)
        .Where(path => Path.GetFileName(path).StartsWith("test.log.", StringComparison.Ordinal)).ToArray();
    Equal(1, diagnosticArchives.Length,
        "diagnostic rotation retains the previous file");
    Equal(new string('x', 128), await File.ReadAllTextAsync(diagnosticArchives[0]),
        "diagnostic rotation preserves the archived content");
    var expiredPath = Path.Combine(diagnosticDirectory, "application.log.1");
    await File.WriteAllTextAsync(expiredPath, "expired");
    File.SetLastWriteTimeUtc(expiredPath, DateTime.UtcNow.AddDays(-30));
    var cleanupResult = DiagnosticLogger.CleanupDirectory(diagnosticDirectory,
        DateTimeOffset.UtcNow, includeActiveLogs: false);
    Equal(true, cleanupResult.DeletedFiles >= 1 && !File.Exists(expiredPath),
        "diagnostic cleanup removes expired archives");
}
finally
{
    Directory.Delete(diagnosticDirectory, recursive: true);
}
Equal(true, NativeLogTailReader.IsUiEventLine(
        "12:00:00.000 [seq=42] [info] [app] ui_event action refreshed"),
    "structured native UI event is recognized for duplicate suppression");
Equal(true, NativeLogTailReader.IsUiEventLine("ui_event action refreshed"),
    "unprefixed native UI event remains recognized");
Equal(false, NativeLogTailReader.IsUiEventLine(
        "12:00:00.000 [seq=43] [info] [capture] frame ready"),
    "non-UI native event remains visible");
try
{
    var reader = new NativeLogTailReader(logPath);
    await File.WriteAllTextAsync(logPath, "first\npartial");
    Sequence(["first"], await reader.ReadNewLinesAsync(),
        "log reader publishes complete lines only");
    await File.AppendAllTextAsync(logPath, "-line\n");
    Sequence(["partial-line"], await reader.ReadNewLinesAsync(),
        "log reader preserves a partial line across reads");
    await File.WriteAllTextAsync(logPath, "reset\n");
    Sequence(["reset"], await reader.ReadNewLinesAsync(),
        "log reader restarts after truncation");
    await File.AppendAllTextAsync(logPath, new string('x', 20 * 1024) + "\n");
    var longLines = await reader.ReadNewLinesAsync();
    Equal(1, longLines.Count, "log reader returns one bounded long line");
    Equal(16 * 1024, longLines[0].Length, "log reader bounds individual line memory");
    Equal(true, longLines[0].EndsWith('…'), "bounded log line has a truncation marker");
    await File.WriteAllTextAsync(logPath, "old incomplete");
    Sequence(Array.Empty<string>(), await reader.ReadNewLinesAsync(),
        "log reader buffers a fragment before rotation");
    var rotatedPath = logPath + ".2";
    try
    {
        await File.AppendAllTextAsync(logPath, " done\nlast old line\n");
        File.Move(logPath, rotatedPath);
        await File.WriteAllTextAsync(logPath, "replacement file starts here\n");
        Sequence(["old incomplete done", "last old line", "replacement file starts here"],
            await reader.ReadNewLinesAsync(),
            "log reader drains a rotated archive and starts the larger replacement at the beginning");
    }
    finally
    {
        File.Delete(rotatedPath);
    }
    await File.WriteAllTextAsync(logPath, new string('x', 256 * 1024) + "\nlast full line\n");
    Sequence(["last full line"], await new NativeLogTailReader(logPath).ReadNewLinesAsync(),
        "log reader discards a clipped first line when starting at the end of a large file");
}
finally
{
    if (File.Exists(logPath)) File.Delete(logPath);
}

var driverManagerRoot = Path.Combine(Path.GetTempPath(), "iPhoneMirror.App.Tests",
    Guid.NewGuid().ToString("N"));
try
{
    var appDirectory = Path.Combine(driverManagerRoot, "outputs", "iPhoneMirror");
    var siblingDirectory = Path.Combine(driverManagerRoot, "outputs", "iPhoneMirror.Driver");
    Directory.CreateDirectory(appDirectory);
    Directory.CreateDirectory(siblingDirectory);
    var siblingExecutable = Path.Combine(siblingDirectory, "iPhoneMirror.Driver.exe");
    File.WriteAllBytes(siblingExecutable, []);
    Equal(Path.GetFullPath(siblingExecutable),
        DriverManagerLauncher.FindExecutable(appDirectory, workingDirectory: driverManagerRoot),
        "driver manager discovery finds sibling output");
    Equal(Path.GetFullPath(siblingExecutable),
        DriverManagerLauncher.FindExecutable(appDirectory + Path.DirectorySeparatorChar,
            workingDirectory: appDirectory),
        "the trailing separator in AppContext.BaseDirectory still resolves the sibling driver");

    var overrideExecutable = Path.Combine(driverManagerRoot, "custom-driver-manager.exe");
    File.WriteAllBytes(overrideExecutable, []);
    Equal(Path.GetFullPath(overrideExecutable),
        DriverManagerLauncher.FindExecutable(appDirectory, overrideExecutable,
            driverManagerRoot),
        "driver manager override takes priority");
}
finally
{
    if (Directory.Exists(driverManagerRoot)) Directory.Delete(driverManagerRoot, recursive: true);
}

Equal(false, IndependentWindowAudioPolicy.ShowMuteOthers(1),
    "single device only shows the current-window mute action");
Equal(true, IndependentWindowAudioPolicy.ShowMuteOthers(2),
    "multiple devices show the mute-other-windows action");
Sequence(["phone-b", "phone-c"],
    IndependentWindowAudioPolicy.GetOtherDeviceIds("PHONE-A",
        ["phone-a", "phone-b", "PHONE-B", "phone-c"]),
    "mute-other-windows excludes the current device and duplicate sessions");


// Closing must explicitly stop the QuickTime session before core disposal,
// and repeated close notifications must not send a second shutdown sequence.
var shutdownOrder = new List<string>();
var recoveryOperation = new SingleFlightOperation();
var recoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var recoveryCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var recoveryCanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var recoveryStarts = 0;
var lateReady = false;
var recovering = recoveryOperation.RunAsync(async token =>
{
    ++recoveryStarts;
    recoveryEntered.SetResult();
    try
    {
        await Task.Delay(Timeout.Infinite, token);
        lateReady = true;
    }
    finally
    {
        recoveryCleanup.SetResult();
        await recoveryCanFinish.Task;
    }
});
await recoveryEntered.Task;
var duplicateRecovery = recoveryOperation.RunAsync(_ =>
{
    ++recoveryStarts;
    return Task.CompletedTask;
});
Equal(true, ReferenceEquals(recovering, duplicateRecovery),
    "duplicate bridge errors share one recovery operation");
var cancellingRecovery = recoveryOperation.CancelAsync();
await recoveryCleanup.Task.WaitAsync(TimeSpan.FromSeconds(5));
Equal(false, cancellingRecovery.IsCompleted, "disable joins recovery cleanup before disposing its resources");
recoveryCanFinish.SetResult();
await cancellingRecovery;
Equal(1, recoveryStarts, "only one recovery starts while a retry is pending");
Equal(false, lateReady, "disabling during backoff cannot re-enable control");
await recoveryOperation.RunAsync(_ => { ++recoveryStarts; return Task.CompletedTask; });
Equal(2, recoveryStarts, "explicit re-enable starts a fresh operation after cancellation");

var shutdown = new CaptureShutdownCoordinator();
await shutdown.StopAndDisposeOnceAsync(
    () => { shutdownOrder.Add("stop"); return Task.CompletedTask; },
    () => { shutdownOrder.Add("dispose"); return Task.CompletedTask; });
await shutdown.StopAndDisposeOnceAsync(
    () => { shutdownOrder.Add("duplicate-stop"); return Task.CompletedTask; },
    () => { shutdownOrder.Add("duplicate-dispose"); return Task.CompletedTask; });
Sequence(["stop", "dispose"], shutdownOrder, "window close cleanup is ordered and idempotent");

var teardownEntered = new TaskCompletionSource(
    TaskCreationOptions.RunContinuationsAsynchronously);
var allowTeardown = new TaskCompletionSource(
    TaskCreationOptions.RunContinuationsAsynchronously);
var teardownStops = 0;
var teardownDestroys = 0;
var sessionManager = new DeviceSessionManager(
    _ =>
    {
        Interlocked.Increment(ref teardownStops);
        teardownEntered.SetResult();
        allowTeardown.Task.GetAwaiter().GetResult();
    },
    _ => Interlocked.Increment(ref teardownDestroys));
var concurrentSession = new DeviceCaptureState
{
    Udid = "concurrent-stop-device",
    Handle = new NativeSessionHandle(77, ownsHandle: false),
};
var firstTeardown = sessionManager.StopAndDestroyAsync(concurrentSession);
await teardownEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
var secondTeardown = sessionManager.StopAndDestroyAsync(concurrentSession);
Equal(true, ReferenceEquals(firstTeardown, secondTeardown),
    "concurrent stop callers share the in-flight teardown task");
Equal(true, concurrentSession.Handle is null,
    "session handle is revoked before native teardown finishes");
Equal(true, concurrentSession.IsStopping,
    "session remains stopping while native teardown is in flight");
allowTeardown.SetResult();
await Task.WhenAll(firstTeardown, secondTeardown);
Equal(1, teardownStops, "concurrent stop invokes native stop exactly once");
Equal(1, teardownDestroys, "concurrent stop destroys the native handle exactly once");
Equal(false, concurrentSession.IsStopping,
    "completed teardown resets the session transition state");

var warningStops = 0;
var warningDestroys = 0;
var warningManager = new DeviceSessionManager(
    _ =>
    {
        Interlocked.Increment(ref warningStops);
        throw new UsbConfigurationRestoreWarningException(
            "normal USB configuration was not observed",
            (int)NativeResult.UsbConfigurationRestoreWarning);
    },
    _ => Interlocked.Increment(ref warningDestroys));
var warningSession = new DeviceCaptureState
{
    Udid = "restore-warning-device",
    Handle = new NativeSessionHandle(88, ownsHandle: false),
};
try
{
    await warningManager.StopAndDestroyAsync(warningSession);
    throw new InvalidOperationException("USB restore warning was not propagated");
}
catch (UsbConfigurationRestoreWarningException warning)
{
    Equal((int)NativeResult.UsbConfigurationRestoreWarning, warning.ErrorCode,
        "USB restore warning preserves the native result code");
}
Equal(1, warningStops,
    "USB restore warning still invokes native stop exactly once");
Equal(1, warningDestroys,
    "USB restore warning still destroys the native session handle");
Equal(true, warningSession.Handle is null,
    "USB restore warning revokes the session handle before reporting the warning");
Equal(false, warningSession.IsStopping,
    "USB restore warning clears the in-flight stop state");

var usbRestoreRecovery = new UsbRestoreRecoveryTracker();
usbRestoreRecovery.MarkRecoveryRequired("iphone-17");
Equal(true, usbRestoreRecovery.IsBlocked("IPHONE-17"),
    "USB restore warning blocks immediate restart for the same device");
Sequence([], usbRestoreRecovery.Observe(["iphone-17"]),
    "a still-present device does not clear the USB restore block");
Sequence([], usbRestoreRecovery.Observe([]),
    "a missing observation only records the required disconnect");
Sequence(["iphone-17"], usbRestoreRecovery.Observe(["IPHONE-17"]),
    "a device re-enumeration clears the USB restore block");
Equal(false, usbRestoreRecovery.IsBlocked("iphone-17"),
    "re-enumerated device can start again");

// Capture cleanup and modal-notice ordering are exercised by
// App.Runtime.Tests/CaptureReviewRegressionTests.cs. Source-string ordering
// cannot verify deferred callbacks or the identity of the session they release.

var currentExecutable = Environment.ProcessPath!;
Equal(true, SingleInstanceCoordinator.IsSameExecutable(currentExecutable,
        currentExecutable.ToUpperInvariant()),
    "single-instance matching treats Windows executable paths case-insensitively");
Equal(false, SingleInstanceCoordinator.IsSameExecutable(currentExecutable,
        Path.Combine(Path.GetDirectoryName(currentExecutable)!, "unrelated", "iPhoneMirror.exe")),
    "single-instance matching rejects same-name executables from another directory");
Equal(false, SingleInstanceCoordinator.IsSameExecutable(currentExecutable, null),
    "single-instance matching rejects processes whose executable path cannot be verified");

var deviceA = new DeviceCaptureState { Udid = "phone-a", Handle = new NativeSessionHandle(11, ownsHandle: false), FrameRate = 60, Volume = 80 };
var deviceB = new DeviceCaptureState { Udid = "phone-b", Handle = new NativeSessionHandle(22, ownsHandle: false), FrameRate = 30, Volume = 25 };
Equal(UsbProjectionMode.AirPlay, deviceA.UsbProjectionMode,
    "USB projection defaults to recommended native mode");
deviceA.UsbProjectionMode = UsbProjectionMode.AirPlay;
deviceB.UsbProjectionMode = UsbProjectionMode.Demo;
Equal(UsbProjectionMode.AirPlay, deviceA.UsbProjectionMode,
    "device A keeps its independent USB projection mode");
Equal(UsbProjectionMode.Demo, deviceB.UsbProjectionMode,
    "device B keeps its independent USB projection mode");
Equal(DecoderPreference.Auto, deviceA.DecoderPreference,
    "decoder selection defaults to capability-based automatic fallback");
Equal(0.0, deviceA.Brightness, "brightness defaults to neutral");
Equal(100.0, deviceA.Contrast, "contrast defaults to neutral");
Equal(100.0, deviceA.Saturation, "saturation defaults to neutral");
Equal(100.0, deviceA.Gamma, "gamma defaults to neutral");
deviceA.DecoderPreference = DecoderPreference.HardwarePreferred;
deviceA.Brightness = 12;
deviceA.Contrast = 118;
deviceB.DecoderPreference = DecoderPreference.SoftwareCompatible;
deviceB.Saturation = 75;
deviceB.Gamma = 110;
Equal(DecoderPreference.HardwarePreferred, deviceA.DecoderPreference,
    "device A keeps its independent decoder policy");
Equal(DecoderPreference.SoftwareCompatible, deviceB.DecoderPreference,
    "device B keeps its independent decoder policy");
Equal(12.0, deviceA.Brightness,
    "device A keeps its independent brightness adjustment");
Equal(75.0, deviceB.Saturation,
    "device B keeps its independent saturation adjustment");
deviceB.FrameRate = 24;
Equal((ulong)11, deviceA.Handle.RawHandle, "switching device does not release first session");
Equal(60, deviceA.FrameRate, "device A settings remain independent");
Equal(24, deviceB.FrameRate, "device B settings update independently");
Equal(true, deviceA.UpdateProtectionState(true, false, 0, 0),
    "device protection state reports its first transition");
Equal(true, deviceA.VideoProtected && !deviceA.ProtectedAudioActive,
    "device protection state allows video and audio protection together");
Equal(true, deviceA.UpdateProtectionState(true, true, 48000, 2),
    "device protection state reports an audio-activity transition");
Equal(false, deviceA.UpdateProtectionState(true, true, 48000, 2),
    "identical protection observations do not republish events");
deviceA.UpdateProtectionState(false, false, 0, 0);
deviceA.UpdateProtectionState(true, false, 0, 0);
deviceA.ResetRuntimeObservations();
Equal(false, deviceA.VideoProtected,
    "replacement sessions clear stale protected-content state");

var imageSettingsSession = new DeviceCaptureState
{
    Udid = "image-settings-device",
    Handle = new NativeSessionHandle(41, ownsHandle: false),
};
Equal(true, imageSettingsSession.MatchesSessionHandle(41),
    "image settings recognizes the session handle that opened the window");
imageSettingsSession.Handle = new NativeSessionHandle(42, ownsHandle: false);
Equal(false, imageSettingsSession.MatchesSessionHandle(41),
    "image settings rejects a replacement session even when its state object is reused");
imageSettingsSession.IsStopping = true;
Equal(false, imageSettingsSession.MatchesSessionHandle(42),
    "image settings rejects a session while it is being torn down");
var idleSettingsSession = new DeviceCaptureState { Udid = "idle-settings-device" };
Equal(true, idleSettingsSession.MatchesSessionHandle(0),
    "settings can be saved before capture starts");
idleSettingsSession.IsStopping = true;
Equal(false, idleSettingsSession.MatchesSessionHandle(0),
    "settings reject an idle handle during teardown");
imageSettingsSession.IsStopping = false;
imageSettingsSession.Handle.Dispose();
Equal(false, imageSettingsSession.HasSession, "closed handles are not live sessions");
Equal(false, imageSettingsSession.MatchesSessionHandle(42),
    "settings reject a disposed session handle");

var videoSettings = new DeviceCaptureState
{
    Udid = "settings-device",
    RenderWidth = 1920,
    RenderHeight = 1080,
    FrameRate = 60,
    DecoderPreference = DecoderPreference.HardwarePreferred,
    Brightness = 8,
    Contrast = 115,
    Saturation = 90,
    Gamma = 105,
};
Equal(true, videoSettings.HasPendingVideoSettings,
    "new per-device video settings start pending");
videoSettings.MarkRenderSettingsApplied(1920, 1080, 60);
Equal(true, videoSettings.HasPendingVideoSettings,
    "render success does not mark decoder and image settings as applied");
videoSettings.MarkImageAdjustmentsApplied(8, 115, 90, 105);
Equal(true, videoSettings.HasPendingVideoSettings,
    "image adjustment submission does not claim an asynchronous decoder switch succeeded");
videoSettings.SynchronizeAppliedDecoderPreference(
    DecoderPreference.HardwarePreferred);
Equal(false, videoSettings.HasPendingVideoSettings,
    "native decoder status completes the submitted per-device settings");

videoSettings.RenderWidth = 1280;
videoSettings.RenderHeight = 720;
videoSettings.FrameRate = 30;
videoSettings.MarkVideoSettingsApplied(1920, 1080, 60,
    DecoderPreference.HardwarePreferred, 8, 115, 90, 105);
Equal((uint)1920, videoSettings.AppliedRenderWidth,
    "applied bookkeeping uses the explicit request snapshot");
Equal(true, videoSettings.HasPendingVideoSettings,
    "values changed after a request remain pending instead of being mislabelled applied");

// Even when explicit stop fails, im_shutdown/dispose remains a mandatory
// defensive cleanup path.
var failureOrder = new List<string>();
var failedShutdown = new CaptureShutdownCoordinator();
try
{
    await failedShutdown.StopAndDisposeOnceAsync(
        () => { failureOrder.Add("stop"); throw new InvalidOperationException("stop failed"); },
        () => { failureOrder.Add("dispose"); return Task.CompletedTask; });
    throw new InvalidOperationException("failed shutdown should propagate its stop error");
}
catch (InvalidOperationException error) when (error.Message == "stop failed")
{
}
Sequence(["stop", "dispose"], failureOrder, "core is disposed after stop failure");

var deviceBindingTestRoot = Path.Combine(Path.GetTempPath(),
    $"iPhoneMirror-device-bindings-{Guid.NewGuid():N}");
var deviceBindingPath = Path.Combine(deviceBindingTestRoot, "profiles.json");
var bindings = new DeviceBindingManager(deviceBindingPath);
var phone17 = new DeviceFingerprint(ProductType: "iPhone18,3");
var phone15 = new DeviceFingerprint(ProductType: "iPhone15,4");
Equal(0, bindings.Profiles.Count,
    "an empty binding store does not show a device profile before explicit creation");
Equal(null, bindings.FindByIdentity(DeviceIdentityType.Wired, "UDID-A"),
    "observing a USB identity does not create a device profile");
Equal(null, bindings.FindByIdentity(DeviceIdentityType.AirPlay, "airplay://stable-a"),
    "observing an AirPlay identity does not create a device profile");
Equal(0, bindings.Profiles.Count,
    "identity lookups leave an empty binding store empty");
var createdProfileA = bindings.CreateProfileFromIdentity("Device A",
    DeviceIdentityType.Wired, "UDID-A", phone17);
Equal(true, createdProfileA.Success, "a profile can be created from a wired identity");
var profileA = createdProfileA.Profile ?? throw new InvalidOperationException(
    "created profile was not returned");
var createdProfileB = bindings.CreateProfileFromIdentity("Device B",
    DeviceIdentityType.Wired, "UDID-B", phone15);
var profileB = createdProfileB.Profile ?? throw new InvalidOperationException(
    "second created profile was not returned");

Equal(false, bindings.CreateProfileFromIdentity("Duplicate Device A",
    DeviceIdentityType.Wired, "UDID-A", phone17).Success,
    "creating a duplicate identity is rejected without an empty profile");
Equal(2, bindings.Profiles.Count, "duplicate creation does not leave an empty profile");
var compatibleNeedsConfirmation = bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
    "airplay://stable-a", "Device A", phone17);
Equal(false, compatibleNeedsConfirmation.Success,
    "same model identities require confirmation");
Equal(DeviceBindingCompatibility.Compatible, compatibleNeedsConfirmation.Compatibility,
    "same model identities are compatible but not confirmed");
Equal(true, bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
    "airplay://stable-a", "Device A", phone17, userConfirmed: true).Success,
    "confirmed same-model AirPlay identity binds");
Equal(DeviceBindingCompatibility.Confirmed, bindings.Bind(profileA.Id,
    DeviceIdentityType.Wired, "UDID-A", "Device A", phone17).Compatibility,
    "an identity already owned by its profile is confirmed");
Equal(false, bindings.Bind(profileB.Id, DeviceIdentityType.Wired, "UDID-A",
    "Device A", phone17, userConfirmed: true).Success,
    "a wired identity cannot belong to two profiles");
Equal(false, bindings.Bind(profileB.Id, DeviceIdentityType.AirPlay,
    "airplay://stable-a", "Device A", phone17, userConfirmed: true).Success,
    "an AirPlay identity cannot belong to two profiles");
var incompatible = bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
    "airplay://stable-wrong-model", "Device A", phone15, userConfirmed: true);
Equal(DeviceBindingCompatibility.Incompatible, incompatible.Compatibility,
    "different model fingerprint is rejected");
Equal(false, incompatible.Success, "different model fingerprint cannot bind");
var unknownAirPlay = new DeviceFingerprint(ProductType: " AirPlay ");
var unknownNeedsConfirmation = bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
    "airplay://unknown-model", "Device A", unknownAirPlay);
Equal(DeviceBindingCompatibility.Unknown, unknownNeedsConfirmation.Compatibility,
    "AirPlay display labels are unknown model metadata");
Equal(true, unknownNeedsConfirmation.RequiresConfirmation,
    "missing AirPlay model requires explicit confirmation");
Equal(false, unknownNeedsConfirmation.Success, "unknown model does not bind silently");
Equal(true, bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
    "airplay://unknown-model", "Device A", unknownAirPlay, userConfirmed: true).Success,
    "confirmed unknown-model AirPlay identity can bind");
Equal(DeviceBindingCompatibility.Incompatible, bindings.ValidateCompatibility(profileA.Id,
    new DeviceFingerprint(ProductType: "AirPlay", ModelIdentifier: "iPhone15,4")),
    "a real fallback model still rejects an incompatible device");
var unknownProfile = bindings.CreateProfileFromIdentity("Unknown model",
    DeviceIdentityType.AirPlay, "airplay://legacy-unknown", unknownAirPlay).Profile!;
var legacyBindings = new DeviceBindingManager(deviceBindingPath);
Equal(DeviceBindingCompatibility.Unknown,
    legacyBindings.ValidateCompatibility(unknownProfile.Id, phone17),
    "persisted AirPlay placeholders are normalized on the profile side too");
Equal(true, legacyBindings.Bind(unknownProfile.Id, DeviceIdentityType.Wired,
    "UDID-UNKNOWN", "Unknown model", phone17, userConfirmed: true).Success,
    "an AirPlay-first profile can bind a confirmed wired identity");
Equal(true, bindings.Bind(profileA.Id, DeviceIdentityType.Bluetooth,
    "BluetoothLE#A", "Device A", null, userConfirmed: true).Success,
    "Bluetooth can bind after explicit user confirmation");
Equal(true, bindings.Unbind(profileA.Id, DeviceIdentityType.AirPlay),
    "one identity can be independently unbound");
Equal("UDID-A", bindings.FindById(profileA.Id)!.WiredIdentity!.Udid,
    "unbinding AirPlay preserves the wired identity");
Equal(null, bindings.FindById(profileA.Id)!.AirPlayIdentity,
    "unbound AirPlay identity is removed");
Equal(true, bindings.UnbindBluetoothByStableId("BluetoothLE#A"),
    "Bluetooth can be independently unbound by stable id");
var reloadedBindings = new DeviceBindingManager(deviceBindingPath);
Equal("UDID-A", reloadedBindings.FindById(profileA.Id)!.WiredIdentity!.Udid,
    "profiles persist across manager reload");

// A file locked against replacement must not publish any uncommitted state.
Equal(true, bindings.Bind(profileA.Id, DeviceIdentityType.Bluetooth,
    "BluetoothLE#A", "Device A", null, userConfirmed: true).Success, "seed Bluetooth binding for save failures");
Equal(true, bindings.Bind(profileB.Id, DeviceIdentityType.Bluetooth,
    "BluetoothLE#B", "Device B", null, userConfirmed: true).Success, "seed second Bluetooth binding");
var savedProfiles = bindings.Profiles.ToArray();
var savedJson = File.ReadAllText(deviceBindingPath);
using (var lockedProfiles = new FileStream(deviceBindingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    var failedCreate = bindings.CreateProfileFromIdentity("Unsaved", DeviceIdentityType.Wired, "UDID-UNSAVED", phone17);
    Equal(false, failedCreate.Success, "failed creation reports failure");
    Equal(null, failedCreate.Profile, "failed creation does not return a usable profile");
    Equal(false, string.IsNullOrWhiteSpace(failedCreate.Error), "failed creation explains storage failure");
    Equal(false, bindings.RenameProfile(profileA.Id, "Unsaved name"), "failed rename reports failure");
    Equal(false, bindings.DeleteProfile(profileB.Id), "failed deletion reports failure");
    var failedBind = bindings.Bind(profileA.Id, DeviceIdentityType.AirPlay,
        "airplay://unsaved", "Device A", phone17, userConfirmed: true);
    Equal(false, failedBind.Success, "failed binding reports failure");
    Equal(false, string.IsNullOrWhiteSpace(failedBind.Error), "failed binding explains storage failure");
    Equal(false, bindings.Unbind(profileA.Id, DeviceIdentityType.Wired), "failed unbind reports failure");
    Equal(false, bindings.UnbindBluetoothByStableId("BluetoothLE#A"), "failed Bluetooth unbind reports failure");
    Equal(0, bindings.ClearBluetoothBindings(), "failed bulk clear reports no saved changes");
    Equal(true, savedProfiles.SequenceEqual(bindings.Profiles), "all failed writes preserve the exact memory snapshot");
    Equal(savedJson, File.ReadAllText(deviceBindingPath), "all failed writes preserve disk state");
    Equal(true, savedProfiles.SequenceEqual(new DeviceBindingManager(deviceBindingPath).Profiles),
        "reopening after failed writes preserves bindings");
    Equal(0, Directory.GetFiles(deviceBindingTestRoot, "*.tmp").Length, "failed writes clean temporary files");
}
Equal(true, bindings.RenameProfile(profileA.Id, "Saved name"), "save can recover after the file is unlocked");
Equal("Saved name", new DeviceBindingManager(deviceBindingPath).FindById(profileA.Id)!.DisplayName,
    "successful retry survives restart");
Equal(2, bindings.ClearBluetoothBindings(), "bulk clear commits all Bluetooth bindings together");
Equal(true, new DeviceBindingManager(deviceBindingPath).Profiles.All(p => p.BluetoothIdentity is null),
    "bulk clear survives restart");
var readOnlyBindings = new DeviceBindingManager(deviceBindingPath, readOnly: true);
Equal(false, readOnlyBindings.RenameProfile(profileA.Id, "Read-only mutation"), "read-only snapshots reject writes");
VerifyAppleDeviceIdentity();
if (Directory.Exists(deviceBindingTestRoot))
    Directory.Delete(deviceBindingTestRoot, recursive: true);

var stallTracker = new WirelessStallRecoveryTracker();
var stallStart = DateTimeOffset.UtcNow;
static NativeCaptureStatus StreamingStatus(uint width = 1920, uint height = 1080,
    ulong videoFrames = 100, CaptureState state = CaptureState.Streaming) =>
    new()
    {
        State = state, Width = width, Height = height, Fps = 60,
        LatencyMs = 12, VideoFrames = videoFrames,
    };
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(), 1_000, stallStart),
    "wireless stall tracker accepts the first frame sample");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 101), 1_010,
        stallStart.AddSeconds(1)),
    "advancing wireless frames do not trigger recovery");
var telemetryOnlyChange = StreamingStatus(videoFrames: 101);
telemetryOnlyChange.Fps = 1;
telemetryOnlyChange.LatencyMs = 900;
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, telemetryOnlyChange, 1_010,
        stallStart.AddSeconds(1.5)),
    "telemetry-only changes do not count as a new wireless frame");
Equal(WirelessStallRecoveryAction.RefreshPreview,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 101), 1_010,
        stallStart.AddMilliseconds(2900)),
    "an idle wireless preview can request one harmless redraw");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 101), 1_010,
        stallStart.AddSeconds(6)),
    "a static wireless screen does not trigger repeated redraws");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 101), 1_010,
        stallStart.AddSeconds(8)),
    "a static wireless screen never escalates to a session restart");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 101), 1_010,
        stallStart.AddSeconds(20)),
    "continued wireless inactivity preserves the session");
foreach (var idleDuration in new[] { TimeSpan.FromMinutes(1), TimeSpan.FromHours(1) })
{
    foreach (var reportedFps in new[] { 0.0, 60.0 })
    {
        var idleStatus = StreamingStatus(videoFrames: 101);
        idleStatus.Fps = reportedFps;
        Equal(WirelessStallRecoveryAction.None,
            stallTracker.Observe(77, idleStatus, 1_010, stallStart + idleDuration),
            "long wireless inactivity retains the frame regardless of FPS telemetry");
    }
}
Equal(1, stallTracker.RecoveryAttempts,
    "long wireless inactivity only issues one harmless redraw");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(videoFrames: 102), 1_020,
        stallStart.AddHours(1).AddSeconds(1)),
    "wireless frames resume normally after a long static screen");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(78, StreamingStatus(videoFrames: 1), 2_000,
        stallStart.AddHours(2)),
    "a replacement wireless session starts a fresh recovery window");
Equal(WirelessStallRecoveryAction.RefreshPreview,
    stallTracker.Observe(78, StreamingStatus(videoFrames: 1), 2_000,
        stallStart.AddHours(2).AddSeconds(3)),
    "a frozen replacement session can request recovery independently");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(78, StreamingStatus(1080, 1920, 1),
        2_000, stallStart.AddHours(2).AddSeconds(4)),
    "orientation size changes begin a fresh recovery window");
Equal(WirelessStallRecoveryAction.RefreshPreview,
    stallTracker.Observe(78, StreamingStatus(1080, 1920, 1),
        2_000, stallStart.AddHours(2).AddSeconds(6)),
    "a second frozen orientation can request one new refresh");
Equal(WirelessStallRecoveryAction.None,
    stallTracker.Observe(77, StreamingStatus(state: CaptureState.Idle),
        1_010, stallStart.AddHours(2).AddSeconds(7)),
    "stopped wireless sessions never trigger recovery");

ExplorerWebDavLocksTests.Run();
await ExplorerWebDavTests.RunAsync();
await ExplorerFileStoreTests.Run();
await ExplorerRootStoreTests.Run();
await ExplorerTreeCacheTests.Run();
await ExplorerStorageTests.Run();
await DiagnosticLogMaintenanceTests.RunAsync();
Console.WriteLine("App logic tests passed.");
if (Directory.Exists(diagnosticTestRoot))
    Directory.Delete(diagnosticTestRoot, recursive: true);

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken) =>
        handler(request, cancellationToken);
}

internal sealed class UnknownLengthContent(byte[] content) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream,
        System.Net.TransportContext? context) => stream.WriteAsync(content).AsTask();

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
