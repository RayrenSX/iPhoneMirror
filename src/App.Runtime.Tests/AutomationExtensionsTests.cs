using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using IPhoneMirror.App.Automation;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static async Task TestApiExtensionsAsync()
    {
        var owner = new AutomationOwnership();
        var backend = new AutomationTestBackend(owner);
        var frames = new List<TouchPoint[]>();
        backend.FrameSent = points => frames.Add(points.ToArray());
        backend.CaptureFrame = (_, _) => Task.FromResult<VideoFrame?>(new VideoFrame(100, 200, 400, 0, new byte[80000]));
        string? spool = null;
        backend.Hub = (action, args, current, ct) =>
        {
            if (!current()) throw new OperationCanceledException();
            if (action == "write_mapped_file")
            {
                spool = JsonSerializer.SerializeToElement(args).GetProperty("sourcePath").GetString();
                if (!System.IO.File.ReadAllBytes(spool!).SequenceEqual(new byte[] { 1, 2, 3 })) throw new Exception("Incorrect upload.");
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { action }));
        };
        var service = new AutomationService(backend, owner, new DeviceInputService())
        { Shortcut = (name, _, current) => Task.FromResult(current() && name == BluetoothShortcutAction.ControlCenter) };
        await using var host = new AutomationApiHost(service, (action, id, enable, ct) =>
            Task.FromResult<object>(new { action, id, enable }));
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var key = new string('E', 64);
        var settings = new AutomationSettings { Enabled = true, Port = port };
        await host.StartAsync(settings, key);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/v1/devices/a/") };
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        static void Check(bool ok, string message)
        { if (!ok) throw new InvalidOperationException(message); }
        var portrait = new AutomationGeometry(100, 200, "test") { OrientationTurns = 0 };
        Check(portrait.Matches((100, 200, 0)) && !portrait.Matches((100, 200, 2)) &&
              !portrait.Matches((100, 200, null)) && !portrait.Matches((200, 100, 1)),
            "An active gesture accepted different frame geometry or lost orientation.");
        async Task<JsonElement> Post(string path, object body, int expected = 200)
        {
            using var reply = await http.PostAsJsonAsync(path, body);
            var json = await reply.Content.ReadFromJsonAsync<JsonElement>();
            Check((int)reply.StatusCode == expected, $"{path}: expected {expected} but received {reply.StatusCode} {json}");
            return json;
        }
        var paths = (await http.GetFromJsonAsync<JsonElement>("/api/v1/openapi.json")).GetProperty("paths");
        foreach (var path in new[] { "prepare", "window/open", "capture/stop", "control/stop", "recording/start",
            "recording/status", "recording/stop", "snapshot", "ocr/region", "files/write", "clipboard/image", "apps/restart" })
            Check(paths.TryGetProperty("/api/v1/devices/{id}/" + path, out _), "Missing OpenAPI endpoint " + path);
        using (var events = await http.GetAsync("/api/v1/events/devices", HttpCompletionOption.ResponseHeadersRead))
        {
            using var reader = new System.IO.StreamReader(await events.Content.ReadAsStreamAsync());
            Check(await reader.ReadLineAsync() == "event: device.snapshot", "Missing initial device event.");
            backend.Geometry++;
            for (int i = 0; i < 2; i++) await reader.ReadLineAsync();
            Check(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)) == "event: geometry.changed", "Missing geometry event.");
        }
        foreach (var op in new[] { "capture/start", "capture/stop", "recording/start", "recording/stop", "control/stop" })
            Check((await Post(op, new { })).GetProperty("action").GetString() == (op == "capture/start" ? "prepare" : op), op);
        Check((await http.GetFromJsonAsync<JsonElement>("orientation")).GetProperty("orientation").GetString() == "portrait", "orientation");
        var snapshot = await Post("snapshot", new { includeOcr = false });
        var png = snapshot.GetProperty("imagePngBase64").GetBytesFromBase64();
        Check(png.Length > 32 && snapshot.GetProperty("device").GetProperty("id").GetString() == "a", "snapshot");
        await Post("ocr/region", new { x = 99, y = 0, width = 2, height = 20 }, 422);
        if (global::Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Count != 0)
        {
            await Post("ocr/full", new { });
            Console.WriteLine("Windows OCR engine recognized the test frame.");
            await Post("ocr/region", new { x = 2, y = 3, width = 80, height = 100 });
            Check((await Post("snapshot", new { includeImage = false })).GetProperty("ocr").TryGetProperty("words", out _), "snapshot OCR");
        }
        await Post("apps/close", new { bundleId = "com.example.app" }, 409);
        var lease = await Post("control/acquire", new { durationSeconds = 60 });
        http.DefaultRequestHeaders.Add("X-Control-Session", lease.GetProperty("sessionToken").GetString());
        await Post("input/key-down", new { key = "CMD" }, 202);
        await Post("input/key", new { key = "C" }, 202);
        await Post("input/key-up", new { key = "CMD" }, 202);
        Check(backend.Events.SequenceEqual(["key:227", "key:6,227", "key:227", "key:"]), "Did not restore held modifier.");
        await Post("input/key-up", new { key = "CMD" }, 400);
        await Post("input/hotkey", new { keys = new[] { "CTRL", "SHIFT", "A" } }, 202);
        await Post("input/hotkey", new { keys = new[] { "CMD", "META" } }, 400);
        await Post("input/shortcut", new { shortcut = "control_center" }, 202);
        await Post("input/shortcut", new { shortcut = "invalid" }, 400);
        await Post("input/pinch", new { x = 20, y = 80, radius = 10, scale = 3 }, 422);
        Check(frames.Count == 0, "Invalid gesture pressed a finger.");
        var hold = System.Diagnostics.Stopwatch.StartNew();
        await Post("input/long-press", new { x = 50, y = 80, duration = 1.0 }, 202);
        Check(hold.ElapsedMilliseconds is >= 990 and < 1450 &&
              frames.Count == 2 && frames[0].Single().Action == "down" && frames[1].Single().Action == "up",
            $"Unexpected long press timing or contacts ({hold.ElapsedMilliseconds} ms).");
        frames.Clear();
        await Post("input/pinch", new { x = 50, y = 80, radius = 10, scale = 2, duration = .05 }, 202);
        Check(frames.All(f => f.Length == 2) && frames.Last().All(p => p.Action == "up") &&
            frames.Last()[0].NormalizedX == .3 && frames.Last()[1].NormalizedX == .7, "Pinch positions");
        await Post("input/rotate", new { x = 50, y = 80, radius = 10, degrees = 90, duration = .05 }, 202);
        var rotated = frames.Last().OrderBy(p => p.PointerId).ToArray();
        Check(rotated[0].NormalizedY == .35 && rotated[1].NormalizedY == .45, "Rotation positions");
        await Post("input/double-tap", new { x = 10, y = 10 }, 202);
        await Post("input/scroll", new { x = 10, y = 10, dy = 80, duration = .05 }, 202);
        await Post("input/swipe-back", new { }, 202);
        Check(frames.Last().Single().EdgeSwipe, "Edge marker missing");
        await Post("input/key-down", new { key = "SHIFT" }, 202);
        await Post("input/touch-down", new { x = 30, y = 100 }, 202);
        await Post("input/key-up", new { key = "SHIFT" }, 202);
        Check(owner.Snapshot().Single() is { HeldKeys.Count: 0, Contacts.Count: 1 }, "Key-up interfered with the held finger.");
        await Post("input/release-all", new { }, 202);
        Check(owner.Snapshot().Single() is { HeldKeys.Count: 0, Contacts.Count: 0 }, "Stuck input");
        await Post("input/key-down", new { key = "SHIFT" }, 202);
        await Post("input/touch-down", new { x = 30, y = 100 }, 202);
        var active = owner.Snapshot().Single();
        backend.FailUp = true;
        active.Contacts.Values.Single().Deadline = 0;
        try
        {
            await Post("input/release-all", new { }, 500);
            Check(active.HeldKeys.Count == 0 && active.Contacts.Count == 1 && backend.Events.Last() == "key:",
                "An expired finger blocked keyboard cleanup.");
        }
        finally { backend.FailUp = false; }
        await Post("input/release-all", new { }, 202);
        foreach (var op in new[] { "close", "restart" })
            Check((await Post("apps/" + op, new { bundleId = "com.example.app" })).GetProperty("action").GetString() == op + "_app", op);
        await Post("apps/restart", new { bundleId = "invalid" }, 422);
        await Post("files/stat", new { path = "../secret" }, 422);
        await Post("files/delete", new { path = "a.txt" }, 422);
        await Post("files/mkdir", new { path = "test" });
        await Post("files/move", new { path = "a", destination = "b", expected = new { path = "a", type = "file", size = 1, modified = 2 } });
        await Post("files/write", new { sourcePath = "C:/test" }, 400);
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("application/octet-stream");
        file.Headers.Add("X-File-Metadata", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { path = "test.bin" })));
        Check((await http.PostAsync("files/write", file)).IsSuccessStatusCode && spool is not null && !System.IO.File.Exists(spool), "Spool leaked");
        using var image = new ByteArrayContent(png);
        image.Headers.ContentType = new("image/jpeg");
        Check((await http.PutAsync("clipboard/image", image)).StatusCode == HttpStatusCode.UnprocessableEntity,
            "PNG data declared as JPEG was accepted.");
        image.Headers.ContentType = new("image/png");
        Check((await http.PutAsync("clipboard/image", image)).StatusCode == HttpStatusCode.NoContent, "Image write failed");
        Check((await http.GetByteArrayAsync("clipboard/image")).Length > 32, "Image read failed");
        await host.StopAsync();
        settings.Permissions = ["device.control"];
        await host.StartAsync(settings, key);
        foreach (var path in new[] { "input/hotkey", "input/key-down", "files/delete", "files/write", "snapshot", "recording/start" })
        {
            await Post(path, new { }, 403);
        }
        Console.WriteLine("PASS extended input, OCR, snapshot, management, device SSE, files, apps, clipboard and scope checks.");
    }
}
