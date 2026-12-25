using System.Text.Json;
using System.Text.Json.Nodes;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Automation;

internal static partial class AutomationOpenApi
{
    private static void DescribeInput(string action, JsonNode input, JsonObject properties, string[] required)
    {
        properties["keys"] = JsonNode.Parse("""{"type":"array","minItems":2,"maxItems":10,"uniqueItems":true,"items":{"type":"string"}}""");
        properties["shortcut"] = new JsonObject { ["type"] = "string",
            ["enum"] = JsonSerializer.SerializeToNode(AutomationService.SystemActions.Keys) };
        foreach (var name in new[] { "radius", "scale" })
            properties[name] = JsonNode.Parse("""{"type":"number","exclusiveMinimum":0}""");
        properties["degrees"] = JsonNode.Parse("""{"type":"number","minimum":-360,"maximum":360,"description":"Clockwise degrees, excluding zero."}""");
        var allowed = required.Append("geometryVersion").ToHashSet();
        if (action is "pinch" or "rotate" or "swipe-back" or "scroll") allowed.Add("duration");
        if (action == "scroll")
        {
            allowed.UnionWith(["dx", "dy"]);
            input["anyOf"] = JsonNode.Parse("""[{"required":["dx"]},{"required":["dy"]}]""");
        }
        foreach (var key in properties.Select(p => p.Key).ToArray())
            if (!allowed.Contains(key)) properties.Remove(key);
        input["description"] = action switch
        {
            "key-down" or "key-up" => "Hold or release one key in the leased session. Release held keys before a system shortcut.",
            "hotkey" => "Pulse simultaneous keys, then restore held keys. Up to six non-modifiers plus SHIFT, CTRL, ALT and CMD.",
            "shortcut" => "Dispatch a supported phone action. Dock requires an iPad.",
            "release-all" => "Lift contacts and release held keys without ending the lease.",
            "swipe-back" => "Swipe inward from the left screen edge.",
            "scroll" => "Move a finger from x,y by dx,dy in capture pixels.",
            "pinch" or "rotate" => "Two fingers initially at x ± radius, y. Scale is a distance multiplier. Degrees rotate clockwise. Duration defaults to 0.35 seconds.",
            _ => input["description"]!.GetValue<string>()
        };
    }

    private delegate void Endpoint(string path, string method, string description, string permission,
        string? request, string? response, int status = 200, bool lease = false);

    private static void AddExtensions(JsonObject schemas, JsonObject paths, Endpoint add)
    {
        const string device = "/api/v1/devices/{id}/";
        const string control = "device.control";
        const string read = "device.read";
        const string capture = "screen.capture";
        const string manage = "device.control, screen.capture";
        schemas["Empty"] = JsonNode.Parse("""{"type":"object","additionalProperties":false}""");
        schemas["Prepare"] = JsonNode.Parse("""{"type":"object","properties":{"enableControl":{"type":"boolean","default":true}}}""");
        schemas["Region"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"required":["x","y","width","height"],"properties":{"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"width":{"type":"integer","minimum":1},"height":{"type":"integer","minimum":1}}}""");
        schemas["SnapshotOptions"] = JsonNode.Parse("""{"type":"object","additionalProperties":false,"properties":{"includeImage":{"type":"boolean","default":true},"includeOcr":{"type":"boolean","default":true}}}""");
        schemas["Observation"] = JsonNode.Parse("""
            {"type":"object","properties":{"geometry":{"$ref":"#/components/schemas/Geometry"},"geometryVersion":{"type":"string"},
            "imagePngBase64":{"type":["string","null"],"contentEncoding":"base64"},"device":{"oneOf":[{"$ref":"#/components/schemas/Device"},{"type":"null"}]},
            "ocr":{"type":["object","null"],"properties":{"text":{"type":"string"},"words":{"type":"array","items":{"type":"object","properties":{
            "text":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"},"width":{"type":"number"},"height":{"type":"number"}}}}}}}}
            """);
        schemas["FileRequest"] = JsonNode.Parse("""
            {"type":"object","additionalProperties":false,"properties":{"root":{"type":"string","default":"media"},"path":{"type":"string","description":"Relative device path."},
            "bundleId":{"type":"string"},"domain":{"type":"string"},"identifier":{"type":"string"},"destination":{"type":"string"},
            "modifiedNs":{"type":"integer","minimum":0},"expected":{"type":"object","description":"Last files/stat result. Omit for create-only writes."},
            "offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":4}}}
            """);
        schemas["Management"] = JsonNode.Parse("""{"type":"object","properties":{"capturing":{"type":"boolean"},"controlAvailable":{"type":"boolean"},"actionRequired":{"type":["string","null"]},"recording":{"type":"boolean"},"pendingSave":{"type":"boolean"},"opened":{"type":"boolean"},"managementVersion":{"type":"integer"},"background":{"type":"boolean"},"mainWindowVisible":{"type":"boolean"},"apiRunning":{"type":"boolean"},"independentWindowOpen":{"type":"boolean"}}}""");
        add("/api/v1/app/status", "get", "Application state", read, null, "Management");
        add(device + "prepare", "post", "Start capture and optionally control before acquiring a lease", manage, "Prepare", "Management");
        add(device + "window/open", "post", "Open the device window", manage, null, "Management");
        foreach (var name in AutomationApiHost.ManagementActions)
        {
            var status = name.EndsWith("/status");
            add(device + name, status ? "get" : "post", status ? "Recording status" : name + " without an active control lease",
                status ? read : manage, null, "Management");
        }
        add(device + "orientation", "get", "Capture orientation and optional native quarter turns", read, null, "Geometry");
        add(device + "snapshot", "post", "Device state with OCR and PNG from one frame", "device.read, screen.capture", "SnapshotOptions", "Observation");
        add(device + "ocr/full", "post", "Full text and word bounds in capture pixels", capture, "Empty", "Observation");
        add(device + "ocr/region", "post", "OCR crop with word bounds in full-frame pixels", capture, "Region", "Observation");
        foreach (var op in new[] { "close", "restart" })
            add(device + "apps/" + op, "post", op + " by bundle ID", control, "AppLaunch", "HubResult", 200, true);
        const string events = "/api/v1/events/devices";
        add(events, "get", "Device state snapshot and changes, sampled once per second", read, null, null);
        paths[events]!["get"]!["responses"]!["200"]!["content"] = JsonNode.Parse("""{"text/event-stream":{"schema":{"type":"string"}}}""");
        const string image = device + "clipboard/image";
        add(image, "get", "Read clipboard image as PNG", "clipboard.read", null, "png");
        paths[image]!["get"]!["responses"]!["200"]!.AsObject().Remove("headers");
        paths[image]!["get"]!["responses"]!["204"] = new JsonObject { ["description"] = "No image" };
        add(image, "put", "Write PNG or JPEG up to 2800000 bytes", "device.control, clipboard.write", null, null, 204, true);
        paths[image]!["put"]!["requestBody"] = JsonNode.Parse("""{"required":true,"content":{"image/png":{"schema":{"type":"string","format":"binary"}},"image/jpeg":{"schema":{"type":"string","format":"binary"}}}}""");
        foreach (var (op, action) in AutomationApiHost.FileActions)
        {
            var path = device + "files/" + op;
            var write = !DeviceHubContract.Require(action).ReadOnly;
            add(path, "post", "Device files " + op, !write ? read : op == "delete" ? "device.control, files.delete" : "device.control, files.write",
                op == "write" ? null : "FileRequest", "HubResult", 200, write);
            if (op != "write") continue;
            var operation = paths[path]!["post"]!;
            operation["requestBody"] = JsonNode.Parse("""{"required":true,"content":{"application/octet-stream":{"schema":{"type":"string","format":"binary"}}}}""");
            operation["parameters"]!.AsArray().Add(JsonNode.Parse("""{"name":"X-File-Metadata","in":"header","required":true,"description":"Base64 of UTF-8 FileRequest JSON. Content-Length required, up to 512 MiB.","schema":{"type":"string"}}"""));
        }
    }
}
