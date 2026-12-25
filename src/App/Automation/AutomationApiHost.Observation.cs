using System.Text.Json;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IPhoneMirror.App.Automation;

internal sealed partial class AutomationApiHost
{
    private sealed record Region([property: System.Text.Json.Serialization.JsonRequired] int X,
        [property: System.Text.Json.Serialization.JsonRequired] int Y, int Width, int Height);
    private sealed record SnapshotOptions(bool IncludeImage = true, bool IncludeOcr = true);

    private void MapObservation(WebApplication app, string principal, Action<string[]> permission)
    {
        foreach (var operation in new[] { "close", "restart" })
            app.MapPost("/api/v1/devices/{id}/apps/" + operation, async (string id, HttpContext c) =>
            {
                permission(["device.control"]);
                var args = await ReadAsync<AppLaunchRequest>(c);
                return Results.Json(await service.ChangeAppAsync(id, principal, Session(c), operation == "restart",
                    args.BundleId, c.RequestAborted));
            });
        app.MapGet("/api/v1/devices/{id}/orientation", async (string id, HttpContext c) =>
        {
            permission(["device.read"]);
            return Results.Json((await service.TargetAsync(id, c.RequestAborted)).Device.Geometry);
        });
        foreach (var operation in new[] { "ocr/full", "ocr/region", "snapshot" })
            app.MapPost("/api/v1/devices/{id}/" + operation, async (string id, HttpContext c) =>
            {
                permission(["screen.capture"]);
                var snapshot = operation == "snapshot";
                if (snapshot) permission(["device.read"]);
                var options = snapshot ? await ReadAsync<SnapshotOptions>(c) : new SnapshotOptions(false);
                var region = operation == "ocr/region" ? await ReadAsync<Region>(c) : null;
                if (operation == "ocr/full") await ReadAsync<EmptyRequest>(c);
                var ct = c.RequestAborted;
                if (!await _ocrWorkers.WaitAsync(0, ct))
                    throw new AutomationException("RATE_LIMITED", "Recognition is busy.", 429);
                try
                {
                    var shot = await service.ScreenshotAsync(id, ct);
                    var geometry = shot.Geometry;
                    object? ocr = null;
                    if (options.IncludeOcr)
                    {
                        var frame = OcrWorkflow.DecodePng(shot.Png);
                        int x = 0, y = 0;
                        if (region is { } r)
                        {
                            if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 ||
                                (long)r.X + r.Width > frame.Width || (long)r.Y + r.Height > frame.Height)
                                throw new AutomationException("INVALID_COORDINATE", "Region must fit the capture frame.", 422);
                            x = r.X; y = r.Y;
                            int stride = checked(r.Width * 4);
                            var pixels = new byte[checked(stride * r.Height)];
                            for (int row = 0; row < r.Height; ++row)
                                Buffer.BlockCopy(frame.Pixels, checked((int)((row + y) * frame.Stride + x * 4)),
                                    pixels, row * stride, stride);
                            frame = new((uint)r.Width, (uint)r.Height, (uint)stride, 0, pixels);
                        }
                        ScreenTextPage page;
                        try { page = await ScreenTextRecognition.ReadPageAsync(frame, ct); }
                        catch (InvalidOperationException)
                        { throw new AutomationException("OCR_UNAVAILABLE", "Install a Windows OCR language and retry.", 503); }
                        ocr = new { text = page.Text, words = page.Words.Select(w => new
                        {
                            text = page.Text[w.Start..w.End], x = x + w.Bounds.X, y = y + w.Bounds.Y,
                            width = w.Bounds.Width, height = w.Bounds.Height
                        }).ToArray() };
                    }
                    var device = snapshot ? (await service.TargetAsync(id, ct)).Device : null;
                    if (device is not null && device.Geometry.Version != geometry.Version)
                        throw new AutomationException("GEOMETRY_CHANGED", "Capture changed during recognition.");
                    return Results.Json(new { geometry, geometryVersion = geometry.Version, ocr, device,
                        imagePngBase64 = options.IncludeImage ? shot.Png : null });
                }
                finally { _ocrWorkers.Release(); }
            });
    }

    private sealed record EmptyRequest;
}
