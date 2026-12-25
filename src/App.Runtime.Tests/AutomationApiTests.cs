using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IPhoneMirror.App.Automation;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunAutomationSettingsTests(string output)
    {
        System.IO.Directory.CreateDirectory(output);
        var app = new App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        typeof(App).GetProperty("IsUiPreviewMode", KeyboardTestMembers)!.SetValue(app, true);
        app.InitializeComponent();
        var window = CreateWorkspaceTestWindow(app, includeNativePreview: false);
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(window.Dispatcher));
        IPhoneMirror.App.Windows.DeveloperToolsWindow? developer = null;
        var keyPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iphoneMirror-ui-key-" + Guid.NewGuid().ToString("N"));
        var settingsPath = keyPath + ".json";
        SetKeyboardField(window, "_automationKeys", new AutomationKeyStore(keyPath));
        app.UpdateSettings.AutomationApi = new AutomationSettings { ScreenshotsPerSecond = 5 };
        void Verify(bool passed, string message)
        { if (!passed) throw new InvalidOperationException(message); }
        void WaitUntil(Func<bool> ready)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(10)) AdvanceDispatcher(TimeSpan.FromMilliseconds(20));
            Verify(ready(), "API settings operation timed out.");
        }
        void OpenDeveloper()
        {
            OpenDeveloperThroughAbout(window);
            developer = (IPhoneMirror.App.Windows.DeveloperToolsWindow)KeyboardField(window, "_developerToolsWindow");
            Verify(developer.IsVisible, "Version click entry did not open developer tools.");
        }
        try
        {
            Verify(window.FindName("ApiEnabled") is null, "API controls remain in ordinary settings.");
            OpenDeveloper();
            foreach (var language in new[] { "zh-CN", "zh-HK", "zh-TW", "ja-JP", "en-US" })
            {
                DisplayLanguage(language);
                AdvanceDispatcher(TimeSpan.FromMilliseconds(120));
                var status = (System.Windows.Controls.TextBlock)developer!.FindName("ApiStatus");
                Verify(status.Text == DisplayL("AutomationStateStopped"), "API status did not follow UI language.");
                Verify(KeyboardField(window, "_automationHost") is null, "Opening developer tools started an API host.");
                AssertVisibleButtonsFit(developer);
                SaveWindowRender(developer, System.IO.Path.Combine(output, "automation-settings-" + language + ".png"));
            }
            var portBox = (System.Windows.Controls.TextBox)developer!.FindName("ApiPort");
            var screenshotRateBox = (System.Windows.Controls.TextBox)developer.FindName("ApiScreenshotRate");
            Verify(new AutomationSettings().ScreenshotsPerSecond == 30 && screenshotRateBox.Text == "5",
                "Screenshot default is not 30 or opening settings overwrote a saved custom limit.");
            var enabled = (System.Windows.Controls.CheckBox)developer.FindName("ApiEnabled");
            portBox.Text = "80";
            KeyboardCall(developer, "OnAutomationApply", developer, new System.Windows.RoutedEventArgs());
            Verify(((System.Windows.Controls.TextBlock)developer.FindName("ApiStatus")).Text == DisplayL("AutomationInvalidPort"), "Invalid port was accepted.");
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            portBox.Text = port.ToString(); enabled.IsChecked = true;
            foreach (var invalidRate in new[] { "0", "31", "x" })
            {
                screenshotRateBox.Text = invalidRate;
                KeyboardCall(developer, "OnAutomationApply", developer, new System.Windows.RoutedEventArgs());
                Verify(((System.Windows.Controls.TextBlock)developer.FindName("ApiStatus")).Text == DisplayL("AutomationInvalidScreenshotRate") &&
                    !window.AutomationRunning, "Invalid screenshot rate started the listener.");
            }
            screenshotRateBox.Text = "30";
            KeyboardCall(developer, "OnAutomationApply", developer, new System.Windows.RoutedEventArgs());
            WaitUntil(() => window.AutomationRunning && app.UpdateSettings.AutomationApi.Enabled);
            Verify(app.UpdateSettings.AutomationApi.ScreenshotsPerSecond == 30, "Applying the screenshot rate left the old limit active.");
            SaveWindowRender(developer, System.IO.Path.Combine(output, "automation-settings-30.png"));
            var key = new AutomationKeyStore(keyPath).LoadOrCreate();
            using var http = new HttpClient { BaseAddress = new Uri(window.AutomationAddress) };
            Verify(http.GetAsync("/api/docs").GetAwaiter().GetResult().IsSuccessStatusCode, "UI enable did not serve docs.");
            Verify(http.GetAsync("/api/v1/devices").GetAwaiter().GetResult().StatusCode == HttpStatusCode.Unauthorized, "UI-started host bypassed authentication.");
            developer.Close(); OpenDeveloper();
            Verify(window.AutomationRunning && ((System.Windows.Controls.CheckBox)developer!.FindName("ApiEnabled")).IsChecked == true,
                "Closing/reopening developer tools lost the running server or configuration.");
            Verify(((System.Windows.Controls.TextBox)developer.FindName("ApiScreenshotRate")).Text == "30",
                "Reopening developer tools lost the screenshot rate.");
            KeyboardCall(developer, "OnAutomationRegenerate", developer, new System.Windows.RoutedEventArgs());
            WaitUntil(() => window.AutomationRunning && new AutomationKeyStore(keyPath).LoadOrCreate() != key);
            http.DefaultRequestHeaders.Add("X-API-Key", key);
            Verify(http.GetAsync("/api/v1/unknown").GetAwaiter().GetResult().StatusCode == HttpStatusCode.Unauthorized, "Old key survived rotation from UI.");
            http.DefaultRequestHeaders.Remove("X-API-Key");
            http.DefaultRequestHeaders.Add("X-API-Key", new AutomationKeyStore(keyPath).LoadOrCreate());
            Verify(http.GetAsync("/api/v1/unknown").GetAwaiter().GetResult().StatusCode == HttpStatusCode.NotFound, "New key did not authenticate.");
            ((System.Windows.Controls.CheckBox)developer.FindName("ApiEnabled")).IsChecked = false;
            KeyboardCall(developer, "OnAutomationApply", developer, new System.Windows.RoutedEventArgs());
            WaitUntil(() => !window.AutomationRunning && !app.UpdateSettings.AutomationApi.Enabled);
            var rebound = new TcpListener(IPAddress.Loopback, port); rebound.Start(); rebound.Stop();
            Verify(((System.Windows.Controls.TextBlock)developer.FindName("ApiStatus")).Text == DisplayL("AutomationStateStopped"), "Stop status is stale.");

            // Exercise real persistence with an isolated file, then inject a
            // filesystem failure. Never read or replace the user's settings.
            var previousStore = KeyboardField(app, "_settingsStore");
            try
            {
                var store = new IPhoneMirror.App.Updater.UpdateSettingsStore(settingsPath);
                SetKeyboardField(app, "_settingsStore", store);
                app.IsUiPreviewMode = false;
                var configuration = window.AutomationConfiguration;
                configuration.Enabled = true;
                configuration.ScreenshotsPerSecond = 17;
                AwaitMapping(window.ConfigureAutomationAsync(configuration, save: true));
                Verify(window.AutomationRunning && store.Load().AutomationApi.Enabled && store.Load().AutomationApi.Port == port &&
                    store.Load().AutomationApi.ScreenshotsPerSecond == 17,
                    "API configuration did not persist.");
                configuration.Enabled = false;
                AwaitMapping(window.ConfigureAutomationAsync(configuration, save: true));
                Verify(!store.Load().AutomationApi.Enabled, "Disabled setting did not persist.");
                SetKeyboardField(app, "_settingsStore", new IPhoneMirror.App.Updater.UpdateSettingsStore(System.IO.Path.Combine(keyPath, "settings.json")));
                configuration.Enabled = true;
                AwaitMapping(window.ConfigureAutomationAsync(configuration, save: true));
                Verify(!window.AutomationRunning && window.AutomationStatusKey == "AutomationSaveFailed" && !app.UpdateSettings.AutomationApi.Enabled,
                    "Save failure left a running API or changed persisted settings.");
                rebound.Start(); rebound.Stop();
            }
            finally
            {
                app.IsUiPreviewMode = true;
                SetKeyboardField(app, "_settingsStore", previousStore);
            }
        }
        finally
        {
            developer?.Close();
            AwaitMapping((Task)KeyboardCall(window, "ShutdownAutomationAsync")!);
            CloseWorkspaceTestWindow(window); app.Shutdown();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            if (System.IO.File.Exists(keyPath)) System.IO.File.Delete(keyPath);
            if (System.IO.File.Exists(settingsPath)) System.IO.File.Delete(settingsPath);
        }
        Console.WriteLine("Developer API settings: entry, five languages, screenshot rate validation/apply/reopen/persistence, enable/auth, rotate, stop/rebind and save-failure cleanup passed.");
        return 0;
    }

    private static int RunAutomationApiTests()
    {
        RunAutomationApiTestsAsync().GetAwaiter().GetResult();
        Console.WriteLine("Automation API integration tests passed.");
        return 0;
    }

    private static async Task TestCaptureSubscriberLimitsAsync()
    {
        var events = new CaptureEvents();
        using var fast = events.Subscribe();
        var idle = Enumerable.Range(0, 7).Select(_ => events.Subscribe()).ToArray();
        try
        {
            try
            {
                using var extra = events.Subscribe();
                throw new InvalidOperationException("A ninth event listener was admitted.");
            }
            catch (AutomationException e) when (e.Status == 429 && e.Code == "RATE_LIMITED") { }

            if (!fast.Reader.TryRead(out var initial) || initial.Name != "capture.snapshot")
                throw new InvalidOperationException("Missing initial snapshot.");
            for (var i = 1; i <= 65; i++)
            {
                events.SetStreaming("phone", i % 2 == 1);
                if (!fast.Reader.TryRead(out var entry) || entry.Id != initial.Id + i ||
                    entry.Name != (i % 2 == 1 ? "capture.started" : "capture.stopped"))
                    throw new InvalidOperationException("A stalled subscriber disrupted another listener.");
            }
            foreach (var listener in idle)
            {
                var count = 0;
                while (listener.Reader.TryRead(out _)) count++;
                if (count != 64) throw new InvalidOperationException("Incorrect event queue bound.");
                await listener.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        finally { foreach (var listener in idle) listener.Dispose(); }
        using var fresh = events.Subscribe();
        if (!fresh.Reader.TryRead(out var snapshot) || snapshot.Name != "capture.snapshot" || snapshot.Id != 65)
            throw new InvalidOperationException("Listener capacity did not recover with a fresh snapshot.");
        Console.WriteLine("PASS capture subscriber limit, slow readers, sequence and recovery.");
    }

    private static async Task TestCaptureStreamAsync(HttpClient http, CaptureEvents events)
    {
        const string endpoint = "/api/v1/events";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task<JsonElement> Next(System.IO.StreamReader reader, string name)
        {
            var id = await reader.ReadLineAsync(deadline.Token);
            var header = await reader.ReadLineAsync(deadline.Token);
            var body = await reader.ReadLineAsync(deadline.Token);
            if (id?.StartsWith("id: ") != true || header != "event: " + name ||
                body?.StartsWith("data: ") != true || await reader.ReadLineAsync(deadline.Token) != "")
                throw new InvalidOperationException($"Unexpected SSE frame {id} {header} for {name}");
            return JsonSerializer.Deserialize<JsonElement>(body[6..]);
        }

        using var response = await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new InvalidOperationException("SSE content type missing.");
        using var stream = new System.IO.StreamReader(await response.Content.ReadAsStreamAsync());
        if ((await Next(stream, "capture.snapshot")).GetProperty("sessions").GetArrayLength() != 0)
            throw new InvalidOperationException("Unexpected active capture.");
        events.SetStreaming("one", false);
        events.SetStreaming("one", true);
        events.SetStreaming("one", true);
        var started = await Next(stream, "capture.started");
        var id = started.GetProperty("sessionId").GetGuid();
        if (started.GetProperty("deviceId").GetString() != AutomationDeviceId.Encode("one") ||
            started.GetProperty("timestamp").GetDateTimeOffset().Offset != TimeSpan.Zero || id == Guid.Empty)
            throw new InvalidOperationException("Invalid capture identity.");
        using var reconnect = await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        using var second = new System.IO.StreamReader(await reconnect.Content.ReadAsStreamAsync());
        if ((await Next(second, "capture.snapshot")).GetProperty("sessions")[0].GetProperty("sessionId").GetGuid() != id)
            throw new InvalidOperationException("Reconnect lost active session.");
        events.SetStreaming("one", false);
        events.SetStreaming("one", false);
        events.SetStreaming("one", true);
        foreach (var reader in new[] { stream, second })
        {
            if ((await Next(reader, "capture.stopped")).GetProperty("sessionId").GetGuid() != id ||
                (await Next(reader, "capture.started")).GetProperty("sessionId").GetGuid() == id)
                throw new InvalidOperationException("Replacement session reused its old ID.");
        }
        events.SetStreaming("one", false);
    }

    private static async Task RunAutomationApiTestsAsync()
    {
        _ = AutomationOpenApi.Document();
        await TestCaptureSubscriberLimitsAsync();
        await TestAutomationTransportAdmissionAsync();
        await TestAutomationTouchFramesAsync();
        await TestApiExtensionsAsync();
        await TestDeviceHubApiAsync();
        await TestDeviceHubCorrelationAsync();
        await TestAutomationClipboardCorrelationAsync();
        await TestAutomationLeaseRecoveryAsync();
        await TestAutomationScreenshotSharingAsync();
        await TestAutomationScreenshotQueueAsync();
        await TestMixedFleetTrafficAsync();
        TestAutomationKeyPersistence();
        var owner = new AutomationOwnership();
        var backend = new AutomationTestBackend(owner);
        var service = new AutomationService(backend, owner, new DeviceInputService());
        var events = new CaptureEvents();
        await using var host = new AutomationApiHost(service, captureEvents: events);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var settings = new AutomationSettings { Enabled = true, Port = port, RequestBurst = 500, RequestsPerSecond = 500 };
        var key = new string('A', 64);
        await host.StartAsync(settings, key);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        void Expect(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        async Task<JsonElement> Json(HttpResponseMessage response) => (await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync())).RootElement.Clone();
        async Task Error(HttpResponseMessage response, int status, string code)
        {
            Expect((int)response.StatusCode == status, $"Expected {status}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            Expect((await Json(response)).GetProperty("error").GetProperty("code").GetString() == code, "Wrong error code.");
        }
        await Error(await http.GetAsync("/api/v1/devices"), 401, "UNAUTHORIZED");
        await Error(await http.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead), 401, "UNAUTHORIZED");
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        foreach (var removed in new[] { "/viewer", "/api/v1/devices/a/audio", "/api/v1/devices/a/preview" })
            await Error(await http.GetAsync(removed), 404, "INVALID_REQUEST");
        await TestCaptureStreamAsync(http, events);
        Expect((await Json(await http.GetAsync("/api/v1/devices"))).GetProperty("devices").GetArrayLength() == 3, "Device list lost sources.");
        Expect((await Json(await http.GetAsync("/api/v1/devices/a"))).GetProperty("id").GetString() == "a", "Wrong device detail.");
        var capabilities = (await Json(await http.GetAsync("/api/v1/devices/a/status"))).GetProperty("capabilities");
        Expect(capabilities.GetProperty("tap").GetBoolean() && capabilities.GetProperty("touchMove").GetBoolean(), "Capabilities missing.");
        await Error(await http.GetAsync("/api/v1/devices/missing"), 404, "DEVICE_NOT_FOUND");
        backend.Online = false;
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { }), 503, "DEVICE_NOT_CONNECTED");
        backend.Online = true;
        backend.HumanBusy = true;
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { }), 409, "CONTROL_LOCKED");
        backend.HumanBusy = false;
        var acquired = await Json(await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { }));
        var session = acquired.GetProperty("sessionToken").GetString()!;
        Expect(acquired.GetProperty("geometry").GetProperty("version").GetString() == "1:1",
            "Acquire did not return the geometry bound to its lease.");
        Expect(!owner.HumanAllowed("phone-a"), "UI admission remained open during API lease.");
        try { using var admission = owner.EnterInput("phone-a"); throw new InvalidOperationException("UI transport bypassed lease."); }
        catch (OperationCanceledException) { }
        // Alias and second client must compete for the same physical lock.
        await Error(await http.PostAsJsonAsync("/api/v1/devices/alias/control/acquire", new { }), 409, "CONTROL_LOCKED");
        Expect((await http.PostAsJsonAsync("/api/v1/devices/b/control/acquire", new { })).IsSuccessStatusCode, "Another device was blocked.");
        http.DefaultRequestHeaders.Add("X-Control-Session", session);
        await Error(await http.PostAsJsonAsync("/api/v1/devices/alias/control/acquire", new { }), 409, "CONTROL_LOCKED");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/alias/input/tap", new { x = 20, y = 30 }), 409, "CONTROL_LOCKED");
        foreach (var (action, body) in new (string, object)[]
        {
            ("tap", new { x = 20, y = 30 }), ("long-press", new { x = 20, y = 30, duration = .05 }),
            ("swipe", new { x1 = 20, y1 = 80, x2 = 20, y2 = 10, duration = .05 }),
            ("touch-path", new { points = new[] { new { x = 10, y = 20 }, new { x = 20, y = 30 }, new { x = 30, y = 10 } }, duration = .05 }),
            ("key", new { key = "ENTER" }), ("text", new { text = "Hello 中文 😀" })
        })
        {
            var response = await http.PostAsJsonAsync("/api/v1/devices/a/input/" + action, body);
            Expect(response.StatusCode == HttpStatusCode.Accepted, action + ": " + await response.Content.ReadAsStringAsync());
        }
        Expect(backend.Events.Count(x => x == "down") == backend.Events.Count(x => x == "up"), "Gestures left held contacts.");
        Expect(backend.Events.Contains("move") && backend.Events.Contains("key:40"), "Existing routes were not used.");
        const string move = "/api/v1/devices/a/input/touch-move";
        var contacts = new ConcurrentQueue<(string Phase, double X, double Y)>();
        backend.TouchSent = (phase, x, y) => contacts.Enqueue((phase, x, y));
        backend.TouchTransform = (x, y) => (y, 1 - x);
        var held = await Json(await http.PostAsJsonAsync("/api/v1/devices/a/input/touch-down", new { x = 10, y = 20 }));
        var touchId = held.GetProperty("touchId").GetString();
        backend.TouchTransform = null; // A newly resolved route would now have a different transform.
        var contactLease = owner.Snapshot().Single(l => l.Token == session);
        var leaseDeadline = contactLease.Deadline;
        var contact = contactLease.Contacts[touchId!];
        contact.Deadline -= 3 * System.Diagnostics.Stopwatch.Frequency;
        var idleDeadline = contact.Deadline;
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/tap", new { x = 10, y = 20 }), 409, "CONTROL_LOCKED");
        await Error(await http.PostAsJsonAsync(move, new { x = 25, y = 100 }), 400, "INVALID_REQUEST");
        await Error(await http.PostAsJsonAsync(move, new { touchId = "wrong", x = 25, y = 100 }), 400, "INVALID_REQUEST");
        await Error(await http.PostAsJsonAsync(move, new { touchId, x = 25, y = 200 }), 422, "INVALID_COORDINATE");
        await Error(await http.PostAsJsonAsync(move, new { touchId, x = 25 }), 422, "INVALID_COORDINATE");
        await Error(await http.PostAsJsonAsync(move, new { touchId, x = 25, y = 100, geometryVersion = "old" }), 409, "GEOMETRY_CHANGED");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/b/input/touch-move", new { touchId, x = 25, y = 100 }), 409, "CONTROL_LOCKED");
        Expect(contact.Deadline == idleDeadline, "Rejected moves extended the held contact.");
        foreach (var (x, y) in new[] { (25, 100), (75, 50) })
        {
            using var response = await http.PostAsJsonAsync(move, new { touchId, x, y, geometryVersion = "1:1" });
            Expect(response.StatusCode == HttpStatusCode.Accepted && (await Json(response)).GetProperty("status").GetString() == "dispatched",
                "Held touch move failed.");
        }
        Expect(contact.Deadline > idleDeadline && contactLease.Deadline == leaseDeadline, "Move should renew only the contact timeout.");
        Expect((await http.PostAsJsonAsync("/api/v1/devices/a/input/touch-up", new { touchId })).StatusCode == HttpStatusCode.Accepted, "Touch release failed.");
        await Error(await http.PostAsJsonAsync(move, new { touchId, x = 25, y = 100 }), 400, "INVALID_REQUEST");
        Expect(contacts.SequenceEqual([("down", .1, .9), ("move", .5, .75), ("move", .25, .25), ("up", .25, .25)]),
            "Drag lost its captured transform, touch sequence or final position.");
        backend.TouchSent = null;
        await TestMultiTouchApiAsync(http, backend, contactLease);
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/tap", new { x = 100, y = 20 }), 422, "INVALID_COORDINATE");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/long-press", new { x = 10, y = 20, duration = 0 }), 422, "INVALID_DURATION");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/touch-path", new { points = new[] { new { x = 10, y = 20 } }, duration = .1 }), 400, "INVALID_REQUEST");
        await Error(await http.PostAsync("/api/v1/devices/a/input/touch-path", new StringContent("{\"points\":[null,{}],\"duration\":0.1}", Encoding.UTF8, "application/json")), 422, "INVALID_COORDINATE");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/text", new { text = new string('x', 65537) }), 400, "INVALID_REQUEST");
        await Error(await http.PostAsync("/api/v1/devices/a/input/tap", new StringContent("{broken", Encoding.UTF8, "application/json")), 400, "INVALID_REQUEST");
        var before = backend.Events.Count;
        Expect((await http.PutAsJsonAsync("/api/v1/devices/a/clipboard", new { text = "clipboard-only" })).StatusCode == HttpStatusCode.NoContent, "Clipboard write failed.");
        Expect(backend.Events.Count == before && backend.ClipboardText == "clipboard-only", "Clipboard write generated input.");
        Expect((await Json(await http.GetAsync("/api/v1/devices/a/clipboard"))).GetProperty("text").GetString() == "clipboard-only", "Clipboard read wrong.");
        var png = await http.GetAsync("/api/v1/devices/a/screenshot");
        var bytes = await png.Content.ReadAsByteArrayAsync();
        Expect(png.Content.Headers.ContentType?.MediaType == "image/png" && bytes.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Screenshot is not PNG.");
        Expect(png.Headers.GetValues(AutomationScreenshot.GeometryHeader).Single() == "1:1", "PNG geometry did not match the acquired lease.");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/ocr", new { text = " " }), 400, "INVALID_REQUEST");
        var screenshotBurst = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => http.GetAsync("/api/v1/devices/a/screenshot")));
        foreach (var response in screenshotBurst)
        {
            using (response)
                Expect(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "image/png",
                    "Default screenshot budget rejected a burst above five requests.");
        }
        backend.Supported = false;
        await Error(await http.GetAsync("/api/v1/devices/a/clipboard"), 422, "CAPABILITY_NOT_SUPPORTED");
        backend.Supported = true;
        var spec = await Json(await http.GetAsync("/api/v1/openapi.json"));
        Expect(spec.GetProperty("openapi").GetString() == "3.1.0" && spec.GetProperty("paths").EnumerateObject().Count() == 60 &&
            spec.GetProperty("paths").GetProperty("/api/v1/devices/{id}/input/touch-batch").GetProperty("post")
                .GetProperty("responses").TryGetProperty("202", out _) &&
            spec.GetProperty("components").GetProperty("schemas").GetProperty("touch-batch").GetProperty("properties")
                .GetProperty("touches").GetProperty("maxItems").GetInt32() == 5 &&
            spec.GetProperty("paths").GetProperty("/api/v1/devices/{id}/input/touch-move").TryGetProperty("post", out _) &&
            spec.GetProperty("components").GetProperty("schemas").GetProperty("touch-move").GetProperty("required")
                .EnumerateArray().Select(p => p.GetString()).SequenceEqual(["touchId", "x", "y"]) &&
            !spec.GetProperty("paths").TryGetProperty("/api/v1/devices/{id}/audio", out _) &&
            !spec.GetProperty("paths").TryGetProperty("/api/v1/devices/{id}/preview", out _) &&
            spec.GetProperty("paths").GetProperty("/api/v1/events").GetProperty("get").GetProperty("responses")
                .GetProperty("200").GetProperty("content").TryGetProperty("text/event-stream", out _) &&
            spec.GetProperty("paths").TryGetProperty("/api/v1/devices/{id}/ocr", out _) &&
            spec.GetProperty("paths").TryGetProperty("/api/v1/devices/{id}/apps/launch", out _) &&
            !spec.GetProperty("paths").TryGetProperty("/api/v1/devices/{id}/coredevice/start", out _), "Incomplete OpenAPI document.");
        var docs = await http.GetStringAsync("/api/docs");
        Expect(docs.Contains("touch-move") && docs.Contains("touch-batch"), "Local docs missing touch-move.");
        Expect(docs.Contains("GET /api/v1/events") && docs.Contains("capture.snapshot") &&
            docs.Contains("capture.started") && docs.Contains("capture.stopped") && docs.Contains("device.read"),
            "Local docs missing the capture subscription contract.");
        using (var crossOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/v1/devices"))
        { crossOrigin.Headers.Add("Origin", "https://example.org"); await Error(await http.SendAsync(crossOrigin), 403, "FORBIDDEN"); }
        // Revocation cancels a running gesture and its finally must release.
        var longPress = http.PostAsJsonAsync("/api/v1/devices/a/input/long-press", new { x = 20, y = 20, duration = 5 });
        await Task.Delay(100);
        var release = await http.PostAsync("/api/v1/devices/a/control/release", null);
        Expect(release.IsSuccessStatusCode, "Release did not drain input.");
        Expect(!(await longPress).IsSuccessStatusCode && owner.HumanAllowed("phone-a"), "Cancelled lease kept ownership or reported success.");
        Expect(backend.Events.Count(x => x == "down") == backend.Events.Count(x => x == "up"), "Cancellation lost touch-up.");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { }), 409, "CONTROL_LOCKED");
        Expect(owner.HumanAllowed("phone-a"), "Renewing a released token silently reclaimed input ownership.");
        await host.StopAsync();
        settings.Permissions = ["screen.capture"];
        await host.StartAsync(settings, key);
        await Error(await http.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead), 403, "FORBIDDEN");
        await Error(await http.PostAsJsonAsync(move, new { touchId, x = 25, y = 100 }), 403, "FORBIDDEN");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/input/touch-batch", new { }), 403, "FORBIDDEN");
        await host.StopAsync();
        settings.Permissions = ["device.read"];
        await host.StartAsync(settings, key);
        using var live = await http.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead);
        Expect(live.IsSuccessStatusCode, "Read-only client could not subscribe.");
        await Error(await http.PostAsJsonAsync("/api/v1/devices/a/control/acquire", new { }), 403, "FORBIDDEN");
        await host.StopAsync();
        settings.Permissions = ["device.read"]; settings.RequestBurst = 1; settings.RequestsPerSecond = 1;
        await host.StartAsync(settings, key);
        Expect((await http.GetAsync("/api/v1/devices")).IsSuccessStatusCode, "Rate bucket did not initialize.");
        await Error(await http.GetAsync("/api/v1/devices"), 429, "RATE_LIMITED");
        await host.StopAsync();
        var rebound = new TcpListener(IPAddress.Loopback, port); rebound.Start(); rebound.Stop();
        settings.RequestBurst = 100;
        var rotatedKey = new string('B', 64);
        await host.StartAsync(settings, rotatedKey);
        await Error(await http.GetAsync("/api/v1/devices"), 401, "UNAUTHORIZED");
        http.DefaultRequestHeaders.Remove("X-API-Key");
        http.DefaultRequestHeaders.Add("X-API-Key", rotatedKey);
        Expect((await http.GetAsync("/api/v1/devices")).IsSuccessStatusCode, "Rotated key was rejected.");
        await host.StopAsync();
        rebound.Start();
        try
        {
            try { await host.StartAsync(settings, key); throw new InvalidOperationException("Occupied port was accepted."); }
            catch (System.IO.IOException) { }
            Expect(host.State == "Failed", "Bind failure did not update host state.");
        }
        finally { rebound.Stop(); }
        await host.StartAsync(settings, key);
        await host.DisposeAsync();
        try { await host.StartAsync(settings, key); throw new InvalidOperationException("Disposed host restarted."); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task TestMultiTouchApiAsync(HttpClient http, AutomationTestBackend backend, AutomationOwnership.Lease lease)
    {
        const string device = "/api/v1/devices/a/";
        var frames = new ConcurrentQueue<IReadOnlyList<TouchPoint>>();
        backend.FrameSent = frames.Enqueue;
        static void Check(bool ok, string message)
        { if (!ok) throw new InvalidOperationException(message); }
        async Task<JsonElement> Send(string path, object body, int status = 202)
        {
            using var reply = await http.PostAsJsonAsync(device + "input/touch-" + path, body);
            var result = await reply.Content.ReadFromJsonAsync<JsonElement>();
            Check((int)reply.StatusCode == status, $"touch-{path} expected {status}, got {reply.StatusCode}: {result}");
            return result;
        }
        async Task CheckLimit(int count)
        {
            backend.MaxTouchPoints = count;
            var status = await http.GetFromJsonAsync<JsonElement>(device + "status");
            var caps = status.GetProperty("capabilities");
            Check(caps.GetProperty("maxTouchPoints").GetInt32() == count &&
                caps.GetProperty("touchBatch").GetBoolean() == (count > 1), "Incorrect transport touch capability.");
        }
        await CheckLimit(1);
        var down = new { action = "down", x = 20, y = 40 };
        await Send("batch", new { touches = new[] { down, down } }, 422);
        var single = (await Send("down", new { x = 10, y = 20 })).GetProperty("touchId").GetString();
        await Send("down", new { x = 20, y = 40 }, 409);
        await Send("up", new { touchId = single });
        await CheckLimit(5);
        frames.Clear();
        var first = (await Send("down", new { x = 10, y = 20 })).GetProperty("touchId").GetString()!;
        var second = (await Send("down", new { x = 30, y = 60 })).GetProperty("touchId").GetString()!;
        var other = await Send("batch", new { touches = Enumerable.Range(4, 3).Select(i => new { action = "down", x = i * 10, y = 60 }) });
        var ids = new[] { first, second }.Concat(other.GetProperty("touchIds").EnumerateArray().Select(e => e.GetString()!)).ToArray();
        var pointers = frames.SelectMany(frame => frame).Select(p => p.PointerId).ToArray();
        Check(frames.Count == 3 && ids.Distinct().Count() == 5 && pointers.Distinct().Count() == 5,
            "Individual and batched downs did not share five distinct slots.");
        var move = new { action = "move", touchId = first, x = 25, y = 50 };
        await Send("down", new { x = 80, y = 50 }, 409);
        await Send("batch", new { touches = Array.Empty<object>() }, 400);
        await Send("batch", new { touches = new object?[] { null } }, 400);
        await Send("batch", new { touches = new[] { move }, x = 30 }, 400);
        await Send("batch", new { touches = Enumerable.Repeat(down, 6) }, 400);
        await Send("batch", new { touches = new[] { move, move } }, 400);
        await Send("batch", new { touches = new object[] { move, new { action = "up", touchId = "foreign" } } }, 400);
        await Send("batch", new { touches = new object[] { move, new { action = "move", touchId = second, x = 100, y = 50 } } }, 422);
        await Send("batch", new { touches = new[] { move }, geometryVersion = "stale" }, 409);
        Check(frames.Count == 3 && lease.Contacts[first].Position == (.1, .1), "A rejected batch partially dispatched.");
        await Send("batch", new { touches = ids.Select((touchId, i) => new { action = "move", touchId, x = 15 + i * 10, y = 80 }) });
        Check(frames.Count == 4 && frames.Last().Select(p => p.PointerId).SequenceEqual(pointers) &&
            frames.Last().All(p => p.Action == "move" && p.NormalizedY == .4), "Five moves did not share one frame.");
        var replacement = await Send("batch", new { touches = new object[] { down, new { action = "up", touchId = second }, move } });
        var replaced = replacement.GetProperty("touchIds");
        Check(replaced[1].GetString() == second && replaced[2].GetString() == first &&
            frames.Last()[0].Action == "up" && frames.Last()[0].PointerId == pointers[1],
            "Full-capacity replacement lost request order or failed to free the slot first.");
        ids[1] = replaced[0].GetString()!;
        await Send("move", new { touchId = second, x = 40, y = 60 }, 400);
        await Send("up", new { touchId = ids[1] });
        var deadline = lease.Contacts[ids[3]].Deadline;
        lease.Contacts[ids[2]].Deadline = 0;
        await Send("move", new { touchId = first, x = 50, y = 100 });
        Check(lease.Contacts.Count == 3 && !lease.Contacts.ContainsKey(ids[2]) && lease.Contacts[ids[3]].Deadline == deadline,
            "Independent expiry or movement affected another contact.");
        await Send("batch", new { touches = new[] { first, ids[3], ids[4] }.Select(touchId => new { action = "up", touchId }) });
        Check(frames.Last().Count == 3 && frames.Last()[0].NormalizedX == .5 && lease.Touch is null, "Batch release lost position or ownership.");
        backend.FrameSent = null;
        Console.WriteLine("Multi-touch: transport limits, mixed actions, five-point frames, atomic validation, replacement and independent expiry passed.");
    }

    private static async Task TestAutomationTouchFramesAsync()
    {
        var owner = new AutomationOwnership();
        using var packets = new System.IO.MemoryStream();
        using var writer = new System.IO.StreamWriter(packets, leaveOpen: true);
        var bridge = new DirectUsbInputBridge { InputAdmission = () => owner.EnterInput("phone-a") };
        SetKeyboardField(bridge, "_stdin", writer);
        SetKeyboardField(bridge, "<IsReady>k__BackingField", true);
        var backend = new AutomationTestBackend(owner) { TouchBridge = bridge };
        await using var service = new AutomationService(backend, owner, new DeviceInputService());
        service.Start();
        await service.AcquireAsync("a", "client", null, 30, default);
        var lease = owner.Snapshot().Single();
        Task<object> Batch(AutomationTouch[] touches) =>
            service.InputAsync("a", "client", lease.Token, "touch-batch", new() { Touches = touches }, default);
        var result = JsonSerializer.SerializeToElement(await Batch(Enumerable.Range(1, 5)
            .Select(i => new AutomationTouch("down", X: 10 * i, Y: 40)).ToArray()));
        var ids = result.GetProperty("touchIds").EnumerateArray().Select(id => id.GetString()!).ToArray();
        var replacement = JsonSerializer.SerializeToElement(await Batch([new("down", X: 80, Y: 90), new("up", ids[0])]));
        ids[0] = replacement.GetProperty("touchIds")[0].GetString()!;
        await Batch(ids.Select((id, i) => new AutomationTouch("move", id, 5 + i * 10, 80)).ToArray());
        await service.ReleaseAsync("a", "client", lease.Token, default);
        var frames = MappingFrames(packets).Select(f => f.GetProperty("points").EnumerateArray().ToArray()).ToArray();
        if (!frames.Select(f => f.Length).SequenceEqual([5, 2, 5, 5]) ||
            frames[1][0].GetProperty("action").GetString() != "up" ||
            frames[2].Any(p => p.GetProperty("action").GetString() != "move") ||
            frames[3].Any(p => p.GetProperty("action").GetString() != "up") ||
            !frames[2].All(move => frames[3].Any(up =>
                move.GetProperty("pointerId").GetInt32() == up.GetProperty("pointerId").GetInt32() &&
                move.GetProperty("normalizedX").GetDouble() == up.GetProperty("normalizedX").GetDouble())) ||
            !owner.HumanAllowed("phone-a"))
            throw new InvalidOperationException("USB batches lost a contact, a final position or lease cleanup.");
        Console.WriteLine("Five-finger USB frames: press, full replacement, move and lease release passed.");
    }

    private static async Task TestAutomationLeaseRecoveryAsync()
    {
        var owner = new AutomationOwnership();
        var backend = new AutomationTestBackend(owner);
        await using var service = new AutomationService(backend, owner, new DeviceInputService());
        service.Start();
        async Task WaitReleased()
        {
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!owner.HumanAllowed("phone-a") && timeout.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
            if (!owner.HumanAllowed("phone-a")) throw new InvalidOperationException("Lease cleanup stalled.");
        }
        async Task<AutomationOwnership.Lease> Hold()
        {
            await service.AcquireAsync("a", "client", null, 30, default);
            var lease = owner.Snapshot().Single();
            await service.InputAsync("a", "client", lease.Token, "touch-down", new() { X = 10, Y = 20 }, default);
            return lease;
        }
        var expired = await Hold();
        await service.InputAsync("a", "client", expired.Token, "touch-move", new() { TouchId = expired.Contacts.Keys.Single(), X = 40, Y = 60 }, default);
        var expiredContact = expired.Contacts.Values.Single();
        expired.Deadline = 0;
        await WaitReleased();
        if (backend.Events.Count(x => x == "up") != 1 || expiredContact.Position != (.4, .3))
            throw new InvalidOperationException("Lease expiry lost the dragged contact or its position.");
        try
        {
            await service.AcquireAsync("a", "client", expired.Token, 30, default);
            throw new InvalidOperationException("Renewing an expired token opened a new lease.");
        }
        catch (AutomationException error) when (error.Code == "CONTROL_LOCKED") { }
        var held = await Hold();
        var geometryRechecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        backend.GeometryUnavailable = () =>
        {
            if (Interlocked.Increment(ref checks) >= 2) geometryRechecked.TrySetResult();
        };
        await geometryRechecked.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await service.InputAsync("a", "client", held.Token, "touch-up", new() { TouchId = held.Contacts.Keys.Single() }, default);
            throw new InvalidOperationException("Unverified geometry admitted input.");
        }
        catch (AutomationException error) when (error.Code == "CONTROL_LOCKED") { }
        backend.GeometryUnavailable = null;
        if (!owner.IsCurrent(held)) throw new InvalidOperationException("A temporary frame-size read failure revoked the lease.");
        backend.Geometry++;
        await WaitReleased();
        if (backend.Events.Count(x => x == "up") != 2) throw new InvalidOperationException("Geometry change lost cleanup on the same session.");
        await Hold();
        backend.Generation++;
        await WaitReleased();
        if (backend.Events.Count(x => x == "up") != 2) throw new InvalidOperationException("Old touch-up reached a replacement session.");

        var idle = await Hold();
        var staleId = idle.Contacts.Keys.Single();
        idle.Contacts[staleId].Deadline = 0;
        try
        {
            await service.InputAsync("a", "client", idle.Token, "touch-move", new() { TouchId = staleId, X = 50, Y = 50 }, default);
            throw new InvalidOperationException("Move revived an expired touch.");
        }
        catch (AutomationException e) when (e.Code == "INVALID_REQUEST") { }
        if (idle.Touch is not null || backend.Events.Last() != "up") throw new InvalidOperationException("Idle touch was not released.");
        await service.InputAsync("a", "client", idle.Token, "touch-down", new() { X = 20, Y = 50 }, default);
        var failed = idle.Contacts.Values.Single();
        backend.TouchSent = (phase, _, _) => { if (phase == "move") throw new System.IO.IOException("simulated move failure"); };
        try
        {
            await service.InputAsync("a", "client", idle.Token, "touch-move", new() { TouchId = idle.Contacts.Keys.Single(), X = 50, Y = 50 }, default);
            throw new InvalidOperationException("Failed move reported success.");
        }
        catch (AutomationException e) when (e.Code == "INPUT_FAILED") { }
        finally { backend.TouchSent = null; }
        if (idle.Touch is not null || failed.Position != (.2, .25) || backend.Events.Last() != "up")
            throw new InvalidOperationException("Failed move did not release at the last dispatched position.");
        await service.RevokeAllAsync();

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try { await service.AcquireAsync("a", "client-" + i, null, 30, default); return true; }
            catch (AutomationException e) when (e.Code == "CONTROL_LOCKED") { return false; }
        }));
        if (attempts.Count(x => x) != 1) throw new InvalidOperationException("Concurrent clients acquired the same phone.");
        var active = owner.Snapshot().Single();
        try
        {
            await service.InputAsync("a", active.Principal, "wrong", "tap", new() { X = 1, Y = 1 }, default);
            throw new InvalidOperationException("Wrong lease token was accepted.");
        }
        catch (AutomationException e) when (e.Code == "CONTROL_LOCKED") { }
        using var cancel = new CancellationTokenSource();
        var gesture = service.InputAsync("a", active.Principal, active.Token, "long-press", new() { X = 10, Y = 20, Duration = 5 }, cancel.Token);
        await Task.Delay(50);
        cancel.Cancel();
        try { await gesture; throw new InvalidOperationException("Cancelled input reported success."); }
        catch (OperationCanceledException) { }
        if (backend.Events.Last() != "up") throw new InvalidOperationException("Request cancellation left a held contact.");
        await service.RevokeAllAsync();
        await service.AcquireAsync("a", "client", null, 30, default);
        active = owner.Snapshot().Single();
        backend.FailUp = true;
        try
        {
            await service.InputAsync("a", "client", active.Token, "tap", new() { X = 10, Y = 20 }, default);
            throw new InvalidOperationException("Failed touch-up reported success.");
        }
        catch (AutomationException e) when (e.Code == "INPUT_FAILED") { }
        if (active.Touch is null || owner.HumanAllowed("phone-a")) throw new InvalidOperationException("Failed touch-up lost cleanup ownership.");
        backend.FailUp = false;
        await service.RevokeAllAsync();
        if (!owner.HumanAllowed("phone-a") || active.Touch is not null) throw new InvalidOperationException("Touch cleanup did not recover.");
        await service.AcquireAsync("a", "client", null, 30, default);
        var mixed = owner.Snapshot().Single();
        await service.InputAsync("a", "client", mixed.Token, "key-down", new() { Key = "CMD" }, default);
        await service.InputAsync("a", "client", mixed.Token, "touch-down", new() { X = 40, Y = 60 }, default);
        var previousKeyUps = backend.Events.Count(x => x == "key:");
        backend.FailUp = true;
        try
        {
            await service.ReleaseAsync("a", "client", mixed.Token, default);
            throw new InvalidOperationException("Failed finger cleanup released the lease.");
        }
        catch (System.IO.IOException) { }
        finally { backend.FailUp = false; }
        if (mixed.HeldKeys.Count != 0 || backend.Events.Count(x => x == "key:") != previousKeyUps + 1)
            throw new InvalidOperationException("Failed finger cleanup stranded the modifier.");
        await service.ReleaseAsync("a", "client", mixed.Token, default);
        if (!owner.HumanAllowed("phone-a") || backend.Events.Count(x => x == "key:") != previousKeyUps + 1)
            throw new InvalidOperationException("Retry duplicated a keyboard release or leaked ownership.");
        var finishKeyboard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releases = 0;
        backend.KeyboardRelease = () =>
        {
            Interlocked.Increment(ref releases);
            return finishKeyboard.Task;
        };
        await service.AcquireAsync("a", "client", null, 30, default);
        var pendingLease = owner.Snapshot().Single();
        try
        {
            await service.ReleaseAsync("a", "client", pendingLease.Token, default);
            throw new InvalidOperationException("Lease was released before the keyboard write finished.");
        }
        catch (AutomationException error) when (error.Status == 503) { }
        if (owner.HumanAllowed("phone-a")) throw new InvalidOperationException("Manual input reopened during release.");
        backend.DeviceIds = ["b"];
        finishKeyboard.SetResult();
        await service.ReleaseAsync("a", "client", pendingLease.Token, default);
        // Also cover a retry that arrives strictly after background cleanup.
        await service.ReleaseAsync("a", "client", pendingLease.Token, default);
        try
        {
            await service.ReleaseAsync("missing", "client", pendingLease.Token, default);
            throw new InvalidOperationException("A completed release masked an unrelated missing device.");
        }
        catch (AutomationException error) when (error.Code == "DEVICE_NOT_FOUND") { }
        if (releases != 1 || !owner.HumanAllowed("phone-a"))
            throw new InvalidOperationException("Retried cleanup duplicated a pending keyboard release or leaked ownership.");
        backend.KeyboardRelease = null;
        backend.DeviceIds = ["a", "alias", "b"];
        var reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeReserve = () => reservation.Task;
        var delayedAcquire = service.AcquireAsync("a", "client", null, 30, default);
        service.Suspend();
        await service.RevokeAllAsync();
        reservation.SetResult();
        try { await delayedAcquire; throw new InvalidOperationException("Queued acquire survived server stop."); }
        catch (AutomationException e) when (e.Code == "CONTROL_NOT_AVAILABLE") { }
        if (owner.Snapshot().Length != 0) throw new InvalidOperationException("Server stop leaked a late lease.");
    }

    private static async Task TestAutomationScreenshotSharingAsync()
    {
        var owner = new AutomationOwnership();
        var backend = new AutomationTestBackend(owner);
        await using var service = new AutomationService(backend, owner, new DeviceInputService());
        var a = new TaskCompletionSource<VideoFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var b = new TaskCompletionSource<VideoFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        backend.CaptureFrame = (id, _) => { Interlocked.Increment(ref count); return id == "b" ? b.Task : a.Task; };
        using var cancellation = new CancellationTokenSource();
        var abandoned = service.ScreenshotAsync("a", cancellation.Token);
        var shared = service.ScreenshotAsync("a", default);
        var isolated = service.ScreenshotAsync("b", default);
        cancellation.Cancel();
        try { await abandoned; throw new InvalidOperationException("Cancelled screenshot waiter completed."); }
        catch (OperationCanceledException) { }
        a.SetResult(new VideoFrame(1, 1, 4, 1, [0, 0, 255, 255]));
        b.SetResult(new VideoFrame(1, 1, 4, 1, [255, 0, 0, 255]));
        var images = await Task.WhenAll(shared, isolated);
        if (count != 2 || images[0].Png.SequenceEqual(images[1].Png)) throw new InvalidOperationException("Screenshot work was duplicated or devices shared pixels.");
        await Task.Delay(30);
        await service.ScreenshotAsync("a", default);
        if (count != 3) throw new InvalidOperationException("Completed screenshot was never evicted.");
    }

    private static async Task TestMixedFleetTrafficAsync()
    {
        const int count = 15;
        var ids = Enumerable.Range(1, count).Select(i => $"fleet-{i}").ToArray();
        var owner = new AutomationOwnership();
        var encodersBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishScreenshots = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        const uint width = 1170, height = 2532;
        var frame = new VideoFrame(width, height, width * 4, 1, new byte[width * height * 4]);
        var backend = new AutomationTestBackend(owner)
        {
            DeviceIds = ids,
            CaptureSize = (width, height),
            GeometryPerDevice = true,
            CaptureFrame = async (_, token) =>
            {
                if (Interlocked.Increment(ref entered) == 2) encodersBusy.TrySetResult();
                await finishScreenshots.Task.WaitAsync(token);
                return frame;
            },
        };
        await using var host = new AutomationApiHost(new(backend, owner, new DeviceInputService()));
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var key = new string('C', 64);
        var settings = new AutomationSettings { Port = port, RequestBurst = count * 2, RequestsPerSecond = 1, ScreenshotsPerSecond = count };
        await host.StartAsync(settings, key);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        var leases = await Task.WhenAll(ids.Select(async id =>
        {
            using var reply = await http.PostAsJsonAsync($"/api/v1/devices/{id}/control/acquire", new { durationSeconds = 30 });
            reply.EnsureSuccessStatusCode();
            var lease = await reply.Content.ReadFromJsonAsync<JsonElement>();
            return (Id: id, Token: lease.GetProperty("sessionToken").GetString()!, Version: lease.GetProperty("geometry").GetProperty("version").GetString()!);
        }));
        var screenshots = ids.Select(id => http.GetAsync($"/api/v1/devices/{id}/screenshot")).ToArray();
        try
        {
            await encodersBusy.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.WhenAll(leases.Select(async lease =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/devices/{lease.Id}/input/tap")
                { Content = JsonContent.Create(new { x = 20, y = 30, geometryVersion = lease.Version }) };
                request.Headers.Add("X-Control-Session", lease.Token);
                using var reply = await http.SendAsync(request);
                if (reply.StatusCode != HttpStatusCode.Accepted)
                    throw new InvalidOperationException($"A concurrent screenshot blocked tap on {lease.Id}: {reply.StatusCode}.");
            })).WaitAsync(TimeSpan.FromSeconds(2));
            if (backend.Events.Count(value => value == "up") != count)
                throw new InvalidOperationException("The fleet did not dispatch a complete tap on each device.");
        }
        finally
        {
            finishScreenshots.TrySetResult();
            var completed = await Task.WhenAll(screenshots);
            for (var i = 0; i < completed.Length; i++)
            {
                using var reply = completed[i];
                if (!reply.IsSuccessStatusCode || !reply.Headers.TryGetValues(AutomationScreenshot.GeometryHeader, out var versions) ||
                    versions.Single() != leases[i].Version)
                    throw new InvalidOperationException($"Fleet screenshot failed or returned another device's geometry: {reply.StatusCode}.");
            }
        }
        Console.WriteLine("Mixed traffic: 15 leases, 15 PNGs at 1170x2532 and 15 taps completed. Taps finished while both PNG workers were blocked.");

        await host.StopAsync();
        settings.ScreenshotsPerSecond = 30;
        await host.StartAsync(settings, key);
        var holdResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.CaptureFrame = async (_, token) =>
        {
            captureEntered.TrySetResult();
            await holdResponse.Task.WaitAsync(token);
            return frame;
        };
        var path = $"/API/V1/DEVICES/{ids[0]}/SCREENSHOT/";
        var readers = Enumerable.Range(0, 30).Select(_ => http.GetAsync(path)).ToList();
        try
        {
            await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(300);
            readers.AddRange(Enumerable.Range(0, 3).Select(_ => http.GetAsync(path)));
            var rejected = await (await Task.WhenAny(readers).WaitAsync(TimeSpan.FromSeconds(2)));
            if ((int)rejected.StatusCode != 429 ||
                !(await rejected.Content.ReadAsStringAsync()).Contains("Too many screenshots are awaiting a response", StringComparison.Ordinal))
                throw new InvalidOperationException("Coalesced screenshots bypassed the HTTP concurrency limit.");
            using var status = await http.GetAsync($"/api/v1/devices/{ids[0]}/status");
            status.EnsureSuccessStatusCode();
        }
        finally
        {
            holdResponse.TrySetResult();
            foreach (var response in await Task.WhenAll(readers)) response.Dispose();
        }
        using var after = await http.GetAsync(path);
        after.EnsureSuccessStatusCode();
        Console.WriteLine("Mixed traffic: 32 coalesced screenshot callers left status responsive; admission recovered after the response.");
    }

    private static void TestAutomationKeyPersistence()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iphoneMirror-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AutomationKeyStore(path);
            var key = store.LoadOrCreate();
            if (key.Length != 64 || new AutomationKeyStore(path).LoadOrCreate() != key ||
                Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(path)).Contains(key))
                throw new InvalidOperationException("API key was not persisted as DPAPI ciphertext.");
            var rotated = store.Regenerate();
            if (rotated == key || store.LoadOrCreate() != rotated) throw new InvalidOperationException("Key rotation failed.");
        }
        finally { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
    }

    private static async Task TestAutomationTransportAdmissionAsync()
    {
        foreach (var transport in new[] { "usb", "wireless" })
        {
            var ownership = new AutomationOwnership();
            var backend = new AutomationTestBackend(ownership);
            var target = await backend.ResolveAsync("a", default);
            using var bytes = new System.IO.MemoryStream();
            using var writer = new System.IO.StreamWriter(bytes, leaveOpen: true);
            var bridge = new DirectUsbInputBridge { InputAdmission = () => ownership.EnterInput("phone-a") };
            SetKeyboardField(bridge, "_stdin", writer);
            SetKeyboardField(bridge, "<IsReady>k__BackingField", true);
            var sendLock = (SemaphoreSlim)KeyboardField(bridge, "_sendLock");
            await sendLock.WaitAsync();
            var queuedUi = bridge.SendKeyboardAsync([4]);
            var oldHuman = ownership.CaptureHumanGuard("phone-a");
            var lease = ownership.Acquire(target, "client", null, 30);
            sendLock.Release();
            try { await queuedUi; throw new InvalidOperationException(transport + ": queued UI input bypassed acquire."); }
            catch (OperationCanceledException) { }
            if (bytes.Length != 0) throw new InvalidOperationException("Rejected input wrote an IPC frame.");
            using (ownership.Use(lease)) await bridge.SendKeyboardAsync([0x28]);
            if (bytes.Length == 0) throw new InvalidOperationException("Lease owner did not reach the existing bridge.");
            ownership.BeginRelease(lease);
            using (ownership.Use(lease)) await bridge.SendKeyboardAsync([], releaseAll: true);
            ownership.FinishRelease(lease);
            if (oldHuman()) throw new InvalidOperationException("Old UI generation revived after release.");
            using var pending = ownership.EnterInput("phone-a");
            try { ownership.Acquire(target, "next", null, 30); throw new InvalidOperationException("Acquire overlapped an admitted write."); }
            catch (AutomationException error) when (error.Code == "CONTROL_LOCKED") { }
        }
    }

    private static async Task TestAutomationClipboardCorrelationAsync()
    {
        using var bytes = new System.IO.MemoryStream();
        using var writer = new System.IO.StreamWriter(bytes, leaveOpen: true);
        var bridge = new DirectUsbInputBridge();
        SetKeyboardField(bridge, "_stdin", writer);
        SetKeyboardField(bridge, "<IsReady>k__BackingField", true);
        SetKeyboardField(bridge, "<SupportsAutomationClipboard>k__BackingField", true);
        JsonElement Frame(int offset)
        {
            var packet = bytes.ToArray();
            var size = BitConverter.ToInt32(packet, offset);
            return JsonDocument.Parse(packet.AsMemory(offset + 4, size)).RootElement.Clone();
        }
        void Reply(string id, long generation, bool success, string? text = null)
        {
            var response = JsonSerializer.SerializeToElement(new { requestId = id, generation, success, text });
            KeyboardCall(bridge, "CompleteAutomationClipboard", response);
        }
        var write = bridge.AutomationClipboardAsync("write_clipboard", "private value", () => true, default);
        var request = Frame(0);
        var id = request.GetProperty("requestId").GetString()!;
        var generation = request.GetProperty("generation").GetInt64();
        Reply("unknown", generation, true);
        Reply(id, generation + 1, true);
        if (write.IsCompleted || request.GetProperty("kind").GetString() != "write_clipboard")
            throw new InvalidOperationException("Clipboard correlation accepted an obsolete response.");
        Reply(id, generation, true);
        await write;
        var offset = (int)bytes.Length;
        using var cancellation = new CancellationTokenSource();
        var paste = bridge.AutomationClipboardAsync("paste_text", "private paste", () => true, cancellation.Token);
        request = Frame(offset);
        id = request.GetProperty("requestId").GetString()!;
        offset = (int)bytes.Length;
        cancellation.Cancel();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (bytes.Length == offset && timer.Elapsed < TimeSpan.FromSeconds(1)) await Task.Delay(5);
        if (bytes.Length == offset || Frame(offset).GetProperty("kind").GetString() != "cancel_clipboard")
            throw new InvalidOperationException("Clipboard cancellation was not sent through the existing bridge.");
        Reply(id, generation, false);
        try { await paste; throw new InvalidOperationException("Cancelled paste reported success."); }
        catch (OperationCanceledException) { }
        if (!bridge.IsReady) throw new InvalidOperationException("Acknowledged clipboard cleanup retired a healthy session.");
    }

    private sealed class AutomationTestBackend(AutomationOwnership ownership) : IAutomationBackend
    {
        internal string[] DeviceIds = ["a", "alias", "b"];
        internal (uint Width, uint Height) CaptureSize = (100, 200);
        internal bool GeometryPerDevice;
        internal bool Online = true, Supported = true, HumanBusy, FailUp;
        internal int Geometry = 1, Generation = 1;
        internal volatile Action? GeometryUnavailable;
        internal Func<string, CancellationToken, Task<VideoFrame?>>? CaptureFrame;
        internal bool ScreenshotReady = true;
        internal Action? ResolvingScreenshot;
        internal Action? BeforeResolveScreenshot;
        internal Func<Task>? KeyboardRelease;
        private int _pointer;
        internal int MaxTouchPoints = CoreDeviceTouchProtocol.MaxSlots;
        internal Action<IReadOnlyList<TouchPoint>>? FrameSent;
        internal DirectUsbInputBridge? TouchBridge;
        internal Action<string, double, double>? TouchSent;
        internal Func<double, double, (double X, double Y)>? TouchTransform;
        internal Func<string, object?, Func<bool>, CancellationToken, Task<JsonElement>>? Hub;
        internal Func<Task>? BeforeReserve;
        internal string ClipboardText = "initial";
        internal readonly ConcurrentQueue<string> Events = new();
        private readonly object _inputSync = new();
        private readonly object _keyboardSession = new();
        private string GeometryVersion(string id, int geometry, int generation) =>
            GeometryPerDevice ? $"{id}:{geometry}:{generation}" : $"{geometry}:{generation}";
        public async Task<IReadOnlyList<AutomationDevice>> GetDevicesAsync(CancellationToken cancellation) =>
            await Task.WhenAll(DeviceIds.Select(async id => (await ResolveAsync(id, cancellation)).Device));
        public Task<AutomationTarget> ResolveAsync(string id, CancellationToken cancellation)
        {
            if (!DeviceIds.Contains(id)) throw new AutomationException("DEVICE_NOT_FOUND", "Missing device.", 404);
            var physical = $"phone-{(id == "alias" ? "a" : id)}";
            var generation = Generation;
            var geometry = Geometry;
            bool SessionCurrent() => Online && generation == Generation;
            bool? CheckCurrent()
            {
                if (!SessionCurrent()) return false;
                if (GeometryUnavailable is not { } unavailable) return geometry == Geometry;
                unavailable();
                return null;
            }
            Task Send(IReadOnlyList<TouchPoint> points, CancellationToken token)
            {
                if (TouchBridge is { } bridge)
                    return bridge.SendTouchBatchAsync(points, 0, 0, token, requireAllContacts: true);
                using var admission = ownership.EnterInput(physical);
                if (!SessionCurrent()) throw new OperationCanceledException();
                if (FailUp && points.Any(p => p.Action == "up")) throw new System.IO.IOException("simulated release failure");
                token.ThrowIfCancellationRequested();
                FrameSent?.Invoke(points);
                foreach (var point in points)
                {
                    TouchSent?.Invoke(point.Action, point.NormalizedX, point.NormalizedY);
                    Events.Enqueue(point.Action);
                }
                return Task.CompletedTask;
            }
            var keyboard = new DirectKeyboardRoute(id, "WiredDirect", _keyboardSession, 1, () => Online,
                (modifiers, usages, guard) =>
                {
                    using var admission = ownership.EnterInput(physical);
                    if (guard is null && usages.Count == 0 && KeyboardRelease is { } release) return release();
                    if (guard?.Invoke() != false) Events.Enqueue("key:" + string.Join(',', usages));
                    return Task.CompletedTask;
                });
            var device = new AutomationDevice(id, "Test phone", "iPhone", "26", "usb", Online, true, null,
                "WiredDirect", true, new(CaptureSize.Width, CaptureSize.Height, GeometryVersion(id, geometry, generation)), new(Supported, Supported, Supported, Supported,
                    Supported, Supported, Supported, Supported, Supported, Supported, Supported, Supported && ScreenshotReady, Supported ? MaxTouchPoints : 0) { Shortcuts = Supported, ClipboardImage = Supported });
            return Task.FromResult(new AutomationTarget(device, id, physical, CheckCurrent,
                guard => new(id, guard, () => Interlocked.Increment(ref _pointer), Send, TouchTransform ?? ((x, y) => (x, y))), keyboard,
                (kind, text, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (kind is not ("read_clipboard" or "read_image")) ClipboardText = text!;
                    if (kind == "paste_text") Events.Enqueue("paste");
                    return Task.FromResult<string?>(ClipboardText);
                }) { SessionCurrent = SessionCurrent, DeviceHub = Hub });
        }
        public Task<AutomationScreenshotTarget> ResolveScreenshotAsync(string id, CancellationToken cancellation)
        {
            if (!DeviceIds.Contains(id)) throw new AutomationException("DEVICE_NOT_FOUND", "Missing device.", 404);
            BeforeResolveScreenshot?.Invoke();
            var generation = Generation;
            var geometry = Geometry;
            var screenshotReady = Supported && ScreenshotReady;
            bool Active() => Online && generation == Generation;
            ResolvingScreenshot?.Invoke();
            return Task.FromResult(new AutomationScreenshotTarget(id, Online, generation, token => screenshotReady
                ? CaptureFrame?.Invoke(id, token) ?? Task.FromResult<VideoFrame?>(new VideoFrame(2, 2, 8, 1, new byte[16]))
                : Task.FromResult<VideoFrame?>(null), Active, frame => Active() && geometry == Geometry
                    ? new(frame.Width, frame.Height, GeometryVersion(id, geometry, generation)) : null));
        }
        public Task<bool> IsHumanInputBusyAsync(string identity, CancellationToken cancellation) => Task.FromResult(HumanBusy);
        public async Task ReserveAsync(string identity, Action reserve, CancellationToken cancellation)
        {
            if (BeforeReserve is not null) await BeforeReserve();
            lock (_inputSync)
            {
                if (HumanBusy) throw new AutomationException("CONTROL_LOCKED", "Human input is active.");
                reserve();
            }
        }
    }
}
