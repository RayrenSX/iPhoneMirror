using System.IO;
using System.Text.Json;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace IPhoneMirror.App.Automation;

internal sealed partial class AutomationApiHost
{
    internal static readonly string[] ManagementActions =
        ["capture/start", "capture/stop", "control/stop", "recording/start", "recording/stop", "recording/status"];
    private readonly SemaphoreSlim _deviceEventSlots = new(4, 4);

    private void MapManagement(WebApplication app, string principal, Action<string[]> permission)
    {
        foreach (var operation in ManagementActions)
        {
            var read = operation == "recording/status";
            app.MapMethods("/api/v1/devices/{id}/" + operation, [read ? "GET" : "POST"], async (string id, HttpContext c) =>
            {
                permission(read ? ["device.read"] : ["device.control", "screen.capture"]);
                if (management is null) throw new AutomationException("UNSUPPORTED_RUNTIME", "Application management is unavailable.", 501);
                return Results.Json(await management(operation == "capture/start" ? "prepare" : operation,
                    id, false, c.RequestAborted));
            });
        }
        app.MapGet("/api/v1/devices/{id}/clipboard/image", async (string id, HttpContext c) =>
        {
            permission(["clipboard.read"]);
            var payload = await service.ClipboardAsync(id, principal, null, false, null, c.RequestAborted, image: true);
            if (string.IsNullOrEmpty(payload)) return Results.NoContent();
            var png = ClipboardImageCodec.EncodePng(ManualClipboardTransfer.DecodeImage(payload));
            return Results.Bytes(png, "image/png");
        });
        app.MapPut("/api/v1/devices/{id}/clipboard/image", async (string id, HttpContext c) =>
        {
            permission(["device.control", "clipboard.write"]);
            if (c.Request.ContentType is not ("image/png" or "image/jpeg"))
                throw new AutomationException("INVALID_REQUEST", "Provide a PNG or JPEG body.", 400);
            LimitUpload(c, ClipboardImageCodec.MaxDeviceImageBytes);
            // Check admission before decoding. ClipboardAsync rechecks after the upload.
            var target = await service.TargetAsync(id, c.RequestAborted);
            service.Ownership.Require(target, principal, Session(c));
            using var buffer = new MemoryStream();
            await c.Request.Body.CopyToAsync(buffer, c.RequestAborted);
            var bytes = buffer.ToArray();
            var matches = c.Request.ContentType == "image/png"
                ? bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                : bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 });
            if (!matches || bytes.Length < 8)
                throw new AutomationException("INVALID_REQUEST", "Image data does not match the declared format.", 422);
            string payload;
            try { payload = ManualClipboardTransfer.EncodeImage(ClipboardImageCodec.Decode(bytes)); }
            catch (Exception e) when (e is IOException or NotSupportedException or InvalidDataException or ArgumentException
                or FormatException or System.Runtime.InteropServices.COMException)
            { throw new AutomationException("INVALID_REQUEST", "Invalid or oversized image.", 422); }
            await service.ClipboardAsync(id, principal, Session(c), true, payload, c.RequestAborted, image: true);
            return Results.NoContent();
        });
        app.MapGet("/api/v1/events/devices", async (HttpContext c) =>
        {
            permission(["device.read"]);
            using var life = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping, c.RequestAborted);
            if (!await _deviceEventSlots.WaitAsync(0, life.Token))
                throw new AutomationException("RATE_LIMITED", "Too many device subscriptions.", 429);
            try { await DeviceEventsAsync(c, life.Token); }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { }
            finally { _deviceEventSlots.Release(); }
        });
    }

    private static void LimitUpload(HttpContext c, long maximum)
    {
        if (c.Request.ContentLength is null || c.Request.ContentLength > maximum)
            throw new AutomationException("INVALID_REQUEST", "Supply a bounded Content-Length.", 413);
        if (c.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = maximum;
    }

    private async Task DeviceEventsAsync(HttpContext c, CancellationToken ct)
    {
        c.Response.ContentType = "text/event-stream";
        Dictionary<string, AutomationDevice>? previous = null;
        async Task Emit(string name, object data) =>
            await c.Response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", ct);
        int ticks = 0;
        while (!ct.IsCancellationRequested)
        {
            var devices = (await service.DevicesAsync(ct)).ToDictionary(d => d.Id);
            if (previous is null) await Emit("device.snapshot", new { devices = devices.Values });
            else
            {
                foreach (var id in previous.Keys.Except(devices.Keys))
                    await Emit("device.removed", new { deviceId = id });
                foreach (var (id, device) in devices)
                {
                    if (!previous.TryGetValue(id, out var prior))
                    {
                        await Emit(device.Online ? "device.connected" : "device.added", device);
                        continue;
                    }
                    if (prior.Online != device.Online)
                        await Emit(device.Online ? "device.connected" : "device.disconnected", device);
                    if (prior.ControlAvailable != device.ControlAvailable || prior.ControlTransport != device.ControlTransport)
                        await Emit("control.changed", device);
                    if (prior.Geometry != device.Geometry) await Emit("geometry.changed", device);
                    if (prior.Capturing != device.Capturing) await Emit("capture.changed", device);
                }
            }
            previous = devices;
            if (++ticks % 15 == 0) await c.Response.WriteAsync(": keep-alive\n\n", ct);
            await c.Response.Body.FlushAsync(ct);
            await Task.Delay(1000, ct);
        }
    }
}
