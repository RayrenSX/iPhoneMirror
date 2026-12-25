using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Automation;

internal static partial class AutomationOpenApi
{
    internal static readonly string[] InputActions = ["tap", "long-press", "touch-down", "touch-move", "touch-up", "touch-batch", "swipe", "touch-path", "key", "text",
        "key-down", "key-up", "hotkey", "shortcut", "release-all", "double-tap", "swipe-back", "scroll", "pinch", "rotate"];
    internal static JsonObject Document()
    {
        var schemas = new JsonObject();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
        schemas["Device"] = options.GetJsonSchemaAsNode(typeof(AutomationDevice));
        schemas["Geometry"] = options.GetJsonSchemaAsNode(typeof(AutomationGeometry));
        schemas["Input"] = options.GetJsonSchemaAsNode(typeof(AutomationInput));
        schemas["Error"] = JsonNode.Parse("""{"type":"object","required":["error","requestId"],"properties":{"error":{"type":"object","required":["code","message"],"properties":{"code":{"type":"string"},"message":{"type":"string"}}},"requestId":{"type":"string"}}}""");
        schemas["Acquire"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"properties":{"durationSeconds":{"type":"integer","minimum":5,"maximum":300,"default":30}}}""");
        schemas["AppLaunch"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"required":["bundleId"],"properties":{"bundleId":{"type":"string","maxLength":512}}}""");
        schemas["HubResult"] = JsonNode.Parse("""{"type":"object","description":"Device operation result. Fields depend on the action."}""");
        schemas["Lease"] = JsonNode.Parse("""{"type":"object","required":["sessionToken","expiresAt","geometry"],"properties":{"sessionToken":{"type":"string"},"expiresAt":{"type":"string","format":"date-time"},"geometry":{"$ref":"#/components/schemas/Geometry"}}}""");
        schemas["OcrQuery"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"required":["text"],"properties":{"text":{"type":"string","minLength":1,"maxLength":100}}}""");
        schemas["OcrMatch"] = JsonNode.Parse("""{"type":"object","properties":{"matched":{"type":"boolean"},"x":{"type":["number","null"]},"y":{"type":["number","null"]},"geometryVersion":{"type":"string"}}}""");
        schemas["Text"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"required":["text"],"properties":{"text":{"type":"string","description":"Maximum 64 KiB UTF-8."}}}""");
        schemas["Dispatched"] = JsonNode.Parse("""{"type":"object","required":["status"],"properties":{"status":{"const":"dispatched"},"touchId":{"type":"string"}}}""");
        schemas["Devices"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("devices"),
            ["properties"] = new JsonObject { ["devices"] = new JsonObject { ["type"] = "array", ["items"] = Ref("Device") } } };
        schemas["Status"] = JsonNode.Parse("""{"type":"object","properties":{"online":{"type":"boolean"},"connection":{"type":"string"},"capturing":{"type":"boolean"},"control":{"type":"object","properties":{"available":{"type":"boolean"},"transport":{"type":["string","null"]},"acquired":{"type":"boolean"},"expiresAt":{"type":["string","null"],"format":"date-time"}}}}}""");
        schemas["Status"]!["properties"]!["connection"] = new JsonObject { ["type"] = "string" };
        schemas["Status"]!["properties"]!["geometry"] = Ref("Geometry");
        schemas["Status"]!["properties"]!["capabilities"] = options.GetJsonSchemaAsNode(typeof(AutomationCapabilities));
        var paths = new JsonObject();
        void Add(string path, string method, string description, string permission, string? request, string? response, int status = 200, bool lease = false)
        {
            var parameters = new JsonArray();
            if (path.Contains("{id}")) parameters.Add(new JsonObject { ["name"] = "id", ["in"] = "path", ["required"] = true,
                ["description"] = "Opaque, URL-safe ID from GET devices. Never substitute a display name or change the selected UI device.",
                ["schema"] = new JsonObject { ["type"] = "string" } });
            if (lease || path.EndsWith("acquire")) parameters.Add(new JsonObject { ["name"] = "X-Control-Session", ["in"] = "header", ["required"] = lease,
                ["description"] = "Token from acquire; supplying it to acquire renews the lease.", ["schema"] = new JsonObject { ["type"] = "string" } });
            var responses = new JsonObject
            {
                [status.ToString()] = new JsonObject { ["description"] = status == 202 ? "Dispatched through the existing transport; device UI effects are not acknowledged." : "Success" }
            };
            if (response is not null) responses[status.ToString()]!["content"] = new JsonObject
            { [response == "png" ? "image/png" : "application/json"] = new JsonObject { ["schema"] = response == "png" ? new JsonObject { ["type"] = "string", ["format"] = "binary" } : Ref(response) } };
            if (response == "png") responses[status.ToString()]!["headers"] = new JsonObject
            {
                [AutomationScreenshot.GeometryHeader] = new JsonObject
                {
                    ["description"] = "Pass this value as geometryVersion when sending input based on this PNG. Read its dimensions from the PNG IHDR.",
                    ["schema"] = new JsonObject { ["type"] = "string" },
                },
            };
            foreach (var code in new[] { 400, 401, 403, 404, 409, 413, 422, 429, 500, 503 })
                responses[code.ToString()] = new JsonObject { ["description"] = Errors, ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = Ref("Error") } } };
            var operation = new JsonObject { ["summary"] = description, ["description"] = "Required permissions: " + permission,
                ["parameters"] = parameters, ["responses"] = responses,
                ["security"] = new JsonArray(new JsonObject { ["ApiKey"] = new JsonArray() }) };
            if (request is not null) operation["requestBody"] = new JsonObject { ["required"] = true,
                ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = Ref(request) } } };
            if (paths[path] is null) paths[path] = new JsonObject();
            paths[path]![method] = operation;
        }
        Add("/api/v1/events", "get", "Stream capture sessions (SSE)", "device.read", null, null);
        paths["/api/v1/events"]!["get"]!["responses"]!["200"] = JsonNode.Parse("""
            {
              "description": "A capture.snapshot with timestamp and sessions [{deviceId, sessionId, startedAt}] precedes capture.started and capture.stopped with deviceId, sessionId and timestamp. UTC timestamps, opaque device IDs, UUID session IDs. Reconnect for a fresh snapshot. No history replay.",
              "content": { "text/event-stream": { "schema": { "type": "string" } } }
            }
            """);
        Add("/api/v1/devices", "get", "List observed device sources", "device.read", null, "Devices");
        Add("/api/v1/devices/{id}", "get", "Get a device", "device.read", null, "Device");
        Add("/api/v1/devices/{id}/status", "get", "Inspect capabilities, geometry and control lease", "device.read", null, "Status");
        Add("/api/v1/devices/{id}/apps", "get", "List installed apps through the prepared CoreDevice bridge", "device.read", null, "HubResult");
        Add("/api/v1/devices/{id}/apps/launch", "post", "Launch an app once without killing its existing process", "device.control", "AppLaunch", "HubResult", 200, true);
        schemas["HubArguments"] = JsonNode.Parse("""{"type":"object","description":"Arguments for an allowlisted action from GET /api/v1/hub/actions. Paths are relative to the selected device media/crash service. Host paths are never accepted here."}""");
        Add("/api/v1/hub/actions", "get", "List published Device Hub actions and readOnly/timeout policy", "device.read", null, "HubResult");
        Add("/api/v1/devices/{id}/hub/{action}", "post", "Invoke a Device Hub action; mutations require a current control lease, use the recording endpoints for capture",
            "device.read for reads; device.control for mutations", "HubArguments", "HubResult");
        ((JsonArray)paths["/api/v1/devices/{id}/hub/{action}"]!["post"]!["parameters"]!).Add(new JsonObject {
            ["name"] = "action", ["in"] = "path", ["required"] = true,
            ["schema"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(DeviceHubContract.Actions.Where(p => p.Value.Public)
                .Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray()) } });
        foreach (var kind in new[] { "apps", "profiles" })
        {
            var path = $"/api/v1/devices/{{id}}/{kind}/install";
            Add(path, "post", kind == "apps" ? "Upload and install an IPA (512 MiB maximum)" :
                "Upload and install a mobileprovision/mobileconfig (8 MiB maximum; may prompt on the phone)",
                "device.control", null, "HubResult", 200, true);
            var operation = paths[path]!["post"]!;
            operation["requestBody"] = JsonNode.Parse("""{"required":true,"content":{"application/octet-stream":{"schema":{"type":"string","format":"binary"}}}}""");
            ((JsonArray)operation["parameters"]!).Add(new JsonObject { ["name"] = "X-File-Name", ["in"] = "header", ["required"] = true,
                ["description"] = "Original package filename; only its extension is used. Supply Content-Length and renew the control lease during a long upload/install.",
                ["schema"] = new JsonObject { ["type"] = "string" } });
        }
        Add("/api/v1/devices/{id}/control/acquire", "post", "Acquire or renew exclusive control", "device.control", "Acquire", "Lease");
        Add("/api/v1/devices/{id}/control/release", "post", "Cancel input and release control", "device.control", null, null, 204, true);
        foreach (var action in InputActions)
        {
            if (action == "touch-batch")
            {
                schemas[action] = JsonNode.Parse("""
                    {"type":"object","required":["touches"],"additionalProperties":false,
                     "description":"Send one change per finger. Coordinates are absolute capture pixels. Omitted contacts stay held. Check capabilities.maxTouchPoints.",
                     "properties":{"geometryVersion":{"type":"string"},"touches":{"type":"array","minItems":1,"maxItems":5,"items":{"oneOf":[
                       {"type":"object","required":["action","x","y"],"additionalProperties":false,"properties":{"action":{"const":"down"},"x":{"type":"number","minimum":0},"y":{"type":"number","minimum":0}}},
                       {"type":"object","required":["action","touchId","x","y"],"additionalProperties":false,"properties":{"action":{"const":"move"},"touchId":{"type":"string"},"x":{"type":"number","minimum":0},"y":{"type":"number","minimum":0}}},
                       {"type":"object","required":["action","touchId"],"additionalProperties":false,"properties":{"action":{"const":"up"},"touchId":{"type":"string"}}}
                     ]}}}}
                    """);
                schemas["TouchBatchResult"] = JsonNode.Parse("""
                    {"type":"object","required":["status","touchIds"],"properties":{"status":{"const":"dispatched"},
                     "touchIds":{"type":"array","minItems":1,"maxItems":5,"items":{"type":"string"},
                     "description":"One ID per action in request order. Down generates a new ID. Move and up echo their ID."}}}
                    """);
                Add("/api/v1/devices/{id}/input/touch-batch", "post", action, "device.control", action, "TouchBatchResult", 202, true);
                continue;
            }
            var input = schemas["Input"]!.DeepClone();
            string[] required = action switch
            {
                "tap" or "touch-down" or "double-tap" or "scroll" => ["x", "y"], "long-press" => ["x", "y", "duration"],
                "touch-move" => ["touchId", "x", "y"],
                "touch-up" => ["touchId"], "swipe" => ["x1", "y1", "x2", "y2", "duration"],
                "touch-path" => ["points", "duration"], "key" or "key-down" or "key-up" => ["key"],
                "hotkey" => ["keys"], "shortcut" => ["shortcut"], "text" => ["text"],
                "pinch" => ["x", "y", "radius", "scale"], "rotate" => ["x", "y", "radius", "degrees"],
                "release-all" or "swipe-back" => [], _ => throw new InvalidOperationException(action)
            };
            input["required"] = new JsonArray(required.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            var properties = (JsonObject)input["properties"]!;
            foreach (var coordinate in new[] { "x", "y", "x1", "y1", "x2", "y2" })
                properties[coordinate] = new JsonObject { ["type"] = "number", ["minimum"] = 0,
                    ["description"] = "Capture pixels; must be less than the corresponding current geometry dimension." };
            properties["duration"] = new JsonObject { ["type"] = "number", ["minimum"] = .05, ["maximum"] = 10 };
            properties["points"] = JsonNode.Parse("""{"type":"array","minItems":2,"maxItems":256,"items":{"type":"object","required":["x","y"],"additionalProperties":false,"properties":{"x":{"type":"number","minimum":0},"y":{"type":"number","minimum":0}}}}""");
            foreach (var name in new[] { "text", "key", "touchId", "geometryVersion" })
                properties[name] = new JsonObject { ["type"] = "string" };
            properties["text"]!["description"] = "Maximum 64 KiB when encoded as UTF-8.";
            input["additionalProperties"] = false;
            input["description"] = action switch
            {
                "touch-down" => "Press at (x, y) in capture pixels. Use the returned touchId for moves and release.",
                "touch-move" => "Move the held touch to (x, y) in capture pixels without lifting. Resets the 10-second idle timeout but does not renew the control lease.",
                "touch-up" => "Release the held touch at its last position.",
                "text" => "Uses the existing paste operation and changes the phone clipboard.",
                "touch-path" => "2..256 points in capture pixels, evenly timed over duration in seconds (0.05..10).",
                _ => "Coordinates are capture pixels, duration is seconds (0.05..10)."
            };
            DescribeInput(action, input, properties, required);
            schemas[action] = input;
            Add("/api/v1/devices/{id}/input/" + action, "post", action,
                action == "text" ? "device.control, keyboard.input, clipboard.write" : action is "key" or "key-up" or "key-down" or "hotkey" or "shortcut" ? "device.control, keyboard.input" : "device.control",
                action, "Dispatched", 202, true);
        }
        Add("/api/v1/devices/{id}/clipboard", "get", "Read the device clipboard without copying into Windows", "clipboard.read", null, "Text");
        Add("/api/v1/devices/{id}/clipboard", "put", "Write the device clipboard without pasting", "device.control, clipboard.write", "Text", null, 204, true);
        Add("/api/v1/devices/{id}/ocr", "post", "Find one unique OCR phrase. Returns normalized center and geometry version, without input.", "screen.capture", "OcrQuery", "OcrMatch");
        Add("/api/v1/devices/{id}/screenshot", "get", "PNG from the existing capture session", "screen.capture", null, "png");
        AddExtensions(schemas, paths, Add);
        return new JsonObject
        {
            ["openapi"] = "3.1.0", ["info"] = new JsonObject { ["title"] = "Mirract Automation API", ["version"] = "1.0.0", ["description"] = Overview },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = "/" }), ["paths"] = paths,
            ["components"] = new JsonObject { ["schemas"] = schemas, ["securitySchemes"] = new JsonObject
                { ["ApiKey"] = new JsonObject { ["type"] = "apiKey", ["in"] = "header", ["name"] = "X-API-Key" } } }
        };
    }
    private static JsonObject Ref(string name) => new() { ["$ref"] = "#/components/schemas/" + name };
    private const string Overview = "Local IPv4 loopback only. Every device endpoint requires X-API-Key. Input requires an exclusive X-Control-Session lease. " +
        "Use returned opaque device IDs and inspect capabilities. BLE supports keyboard, not absolute touch or clipboard. " +
        "Coordinates use the current native screenshot frame: origin top-left, 0 <= x < width, 0 <= y < height; not iOS logical points or preview pixels. " +
        "Resolution/orientation/calibration changes invalidate geometry. Acquire leases for 5..300 seconds (default 30), renew explicitly, release in finally. " +
        "A held touch expires after 10 seconds of inactivity or when the lease ends. Input responses mean dispatched, not a device UI acknowledgement. Do not automatically retry input. " +
        "Tap example: {\"x\":500,\"y\":800}. First verify those coordinates fit status.geometry. Read the local docs page for examples.";
    private const string Errors = "INVALID_REQUEST / UNAUTHORIZED / FORBIDDEN / DEVICE_NOT_FOUND / DEVICE_NOT_CONNECTED / CONTROL_NOT_AVAILABLE / CONTROL_LOCKED / CAPABILITY_NOT_SUPPORTED / INVALID_COORDINATE / INVALID_DURATION / GEOMETRY_CHANGED / INPUT_FAILED / CLIPBOARD_UNAVAILABLE / SCREENSHOT_UNAVAILABLE / RATE_LIMITED / INTERNAL_ERROR. 429 includes Retry-After.";
    internal static string Docs => """
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
        <title>Mirract Automation API</title><style>body{font:16px system-ui;max-width:900px;margin:40px auto;padding:0 24px;line-height:1.65;color:#172033}code,pre{background:#eef2f7;padding:3px 6px;border-radius:5px}pre{padding:18px;overflow:auto}li{margin:10px 0}</style>
        <h1>Mirract Automation API v1</h1><p>Use your preferred HTTP client from Python, C#, Node.js or PowerShell.</p>
        <p><a href="/api/v1/openapi.json">Download the OpenAPI 3.1 contract</a>. This page works offline and contains no credentials.</p>
        <h2>Connect</h2><p>Click the version on the About page five times to open Developer tools, then enable Automation API and click Apply. Copy the address and API key. Send <code>X-API-Key</code> on all device requests. Never put credentials in a URL.</p>
        <h2>Capture session events</h2>
        <p>Subscribe to <code>GET /api/v1/events</code> with the API key and <code>device.read</code> permission. No reverse control or control lease is required. Each SSE connection begins with <code>capture.snapshot</code>. Replace your session list with its <code>sessions</code> array. Match <code>capture.started</code> and <code>capture.stopped</code> by <code>deviceId</code> and <code>sessionId</code>. Reconnect for a fresh snapshot. Missed events are not replayed.</p>
        <h2>Control a device</h2><p>Enable reverse control in Mirract before sending input.</p>
        <ol><li><code>GET /api/v1/devices</code>: use an opaque returned ID.</li><li><code>GET /api/v1/devices/{id}/status</code>: inspect capabilities and geometry.</li><li><code>POST /api/v1/devices/{id}/control/acquire</code> with <code>{"durationSeconds":30}</code>.</li><li>Send the returned token in <code>X-Control-Session</code> for input and clipboard writes.</li><li>Always <code>POST /api/v1/devices/{id}/control/release</code> in a finally block. Renew using acquire with the same session header.</li></ol>
        <h2>Input</h2><p>POST under <code>/api/v1/devices/{id}/input/</code>:</p>
        <pre>tap         {"x":500,"y":800}
        long-press  {"x":500,"y":800,"duration":1.5}
        swipe       {"x1":500,"y1":800,"x2":500,"y2":200,"duration":0.5}
        touch-path  {"points":[{"x":500,"y":800},{"x":510,"y":500}],"duration":0.8}
        touch-down  {"x":500,"y":800}       → touchId
        touch-move  {"touchId":"returned-id","x":510,"y":500}
        touch-up    {"touchId":"returned-id"}
        key         {"key":"ENTER"}
        text        {"text":"Hello"}</pre>
        <p>Coordinates are pixels of the device's native screenshot, with top-left origin and exclusive width/height bounds. They are not WPF coordinates or iOS logical points. Check dimensions before using the examples. Duration is seconds, 0.05–10. Paths contain 2–256 evenly timed points. Refresh status and reacquire on geometry changes.</p>
        <p>When <code>capabilities.touchMove</code> is true, send successive <code>touch-move</code> requests one at a time with the same <code>touchId</code>. Each successful move resets the 10-second idle timeout. Renew the control lease separately. <code>touch-up</code> lifts at the last position.</p>
        <h2>Multiple fingers</h2>
        <p>Each <code>touch-down</code> creates an independent contact up to <code>capabilities.maxTouchPoints</code> (0, 1 or 5). When <code>capabilities.touchBatch</code> is true, POST 1–5 changes to <code>/api/v1/devices/{id}/input/touch-batch</code>. Use the returned <code>touchIds</code> in request order in place of A and B below. Send one request at a time.</p>
        <pre>{"touches":[{"action":"down","x":300,"y":500},{"action":"down","x":500,"y":500}]}
        {"touches":[{"action":"move","touchId":"A","x":250,"y":500},{"action":"move","touchId":"B","x":550,"y":500}]}
        {"touches":[{"action":"up","touchId":"A"},{"action":"up","touchId":"B"}]}</pre>
        <p>Each finger has its own 10-second idle timeout. Omitted fingers stay in place. Use each ID once per request. Release all fingers before sending other gestures, keys or text. Ending the lease lifts all fingers.</p>
        <p>Key names: A–Z, 0–9, ENTER, ESCAPE, TAB, SPACE, BACKSPACE, DELETE, INSERT, LEFT, UP, RIGHT, DOWN, HOME, END, PAGEUP, PAGEDOWN, SHIFT, CTRL, ALT, F3–F12. Text input uses the existing paste operation and changes the phone clipboard.</p>
        <h2>Additional controls</h2>
        <p>Input actions include key-down, key-up, hotkey, shortcut, release-all, double-tap, swipe-back, scroll, pinch and rotate. Use capture pixels. A positive rotation is clockwise.</p>
        <pre>hotkey  {"keys":["CMD","C"]}
        shortcut {"shortcut":"control_center"}
        pinch {"x":400,"y":600,"radius":100,"scale":1.5,"duration":0.4}
        rotate {"x":400,"y":600,"radius":100,"degrees":90}</pre>
        <p>Use POST ocr/full, ocr/region or snapshot for text and pixel bounds. GET orientation for frame direction. Subscribe to GET /api/v1/events/devices for status changes. See the OpenAPI document for apps/close, apps/restart, files, clipboard/image, capture, recording and control/stop.</p>
        <h2>Clipboard and screenshots</h2><p><code>GET /api/v1/devices/{id}/clipboard</code> returns <code>{"text":"..."}</code>. <code>PUT</code> with that body writes without pasting. Reads use the phone, not Windows. These operations require a bridge with clipboard RPC support.</p><p><code>GET /api/v1/devices/{id}/screenshot</code> returns image/png from existing capture. Start mirroring and wait for a frame first. BLE keyboard availability does not imply absolute touch or clipboard support.</p>
        <h2>Permissions, errors and limits</h2><p>Scopes: device.read, device.control, screen.capture, keyboard.input, clipboard.read, clipboard.write. Text needs keyboard.input, clipboard.write and device.control. Error responses contain <code>error.code</code>, <code>error.message</code> and requestId. See OpenAPI for all status codes.</p>
        <p>Default limits: 60 general requests/s (burst 120), a separate budget of 30 screenshots/s, two PNG encoders, 64 KiB UTF-8 text and 128 KiB JSON. Screenshot requests for the same source share pending work. The PNG response includes X-Screenshot-Geometry-Version for input based on that image. Busy devices return 409 and rate limits return 429 with Retry-After. A 202 response confirms dispatch only. UI can reclaim control in Developer tools.</p>
        </html>
        """;
}
