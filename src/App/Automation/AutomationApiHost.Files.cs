using System.IO;
using System.Text.Json;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Services.Automation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IPhoneMirror.App.Automation;

internal sealed partial class AutomationApiHost
{
    internal static readonly IReadOnlyDictionary<string, string> FileActions = new Dictionary<string, string>()
    {
        ["roots"] = "explorer_roots", ["apps"] = "shared_document_apps", ["stat"] = "stat_file",
        ["mkdir"] = "make_directory", ["move"] = "move_file", ["delete"] = "delete_mapped_file",
        ["set-time"] = "set_mapped_file_time", ["write"] = "write_mapped_file"
    };

    private sealed record FileRequest(string Root = "media", string Path = "", string? BundleId = null,
        string? Destination = null, JsonElement? Expected = null, long? ModifiedNs = null,
        int Offset = 0, int Limit = 4, string? Domain = null, string? Identifier = null);

    private static bool Relative(string? path) => !string.IsNullOrEmpty(path) && path.Length <= 4096 &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 && path.Split('/').All(segment => segment is not ("" or "." or ".."));

    private static async Task<FileRequest> FileArgumentsAsync(string operation, HttpContext c)
    {
        FileRequest args;
        if (operation == "write")
        {
            if (c.Request.ContentType != "application/octet-stream" || c.Request.Headers["X-File-Metadata"].Count != 1)
                throw new AutomationException("INVALID_REQUEST", "Provide binary data and base64 JSON in X-File-Metadata.", 400);
            LimitUpload(c, 512L * 1024 * 1024);
            try
            {
                args = JsonSerializer.Deserialize<FileRequest>(Convert.FromBase64String(c.Request.Headers["X-File-Metadata"].ToString()), Json)
                    ?? throw new JsonException();
            }
            catch (FormatException) { throw new AutomationException("INVALID_REQUEST", "Invalid file metadata.", 400); }
        }
        else args = await ReadAsync<FileRequest>(c);
        if (operation == "roots" && (args.Offset is < 0 or > 10000 || args.Limit is < 1 or > 4))
            throw new AutomationException("INVALID_REQUEST", "Provide offset 0..10000 and limit 1..4.", 422);
        if (operation is "roots" or "apps") return args;
        if (operation == "set-time" && args.ModifiedNs is null or < 0)
            throw new AutomationException("INVALID_REQUEST", "Provide nonnegative modifiedNs.", 422);
        if ((args.Root is not ("media" or "documents" or "container") &&
             !(operation == "stat" && args.Root is "crashes" or "coredevice" or "symbols" or "system")) ||
            !(operation == "stat" && args.Path == "") && !Relative(args.Path) ||
            operation == "move" && !Relative(args.Destination))
            throw new AutomationException("INVALID_REQUEST", "Choose a device root and a relative path.", 422);
        if (operation is "move" or "delete" or "set-time" && args.Expected is not { ValueKind: JsonValueKind.Object })
            throw new AutomationException("INVALID_REQUEST", "Pass the current stat result as expected.", 422);
        if (args.Expected is { } expected && (expected.ValueKind != JsonValueKind.Object ||
            !expected.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String || path.GetString() != args.Path))
            throw new AutomationException("INVALID_REQUEST", "Expected metadata must match the device path.", 422);
        return args;
    }

    private void MapFiles(WebApplication app, string principal, Action<string[]> permission)
    {
        foreach (var (operation, action) in FileActions)
        {
            var policy = DeviceHubContract.Require(action);
            app.MapPost("/api/v1/devices/{id}/files/" + operation, async (string id, HttpContext c) =>
            {
                if (policy.ReadOnly) permission(["device.read"]);
                else permission(["device.control", operation == "delete" ? "files.delete" : "files.write"]);
                var a = await FileArgumentsAsync(operation, c);
                return Results.Json(await service.DeviceHubOperationAsync(id, principal, Session(c), policy,
                    async (target, current, ct) =>
                    {
                        // Explicit fields only. No HTTP argument can select a host file, recursive delete or overwrite on move.
                        if (operation == "apps") return await target.DeviceHub!(action, new { }, current, ct);
                        if (operation == "roots") return await target.DeviceHub!(action, new { offset = a.Offset, limit = a.Limit }, current, ct);
                        if (operation != "write") return await target.DeviceHub!(action, new
                        {
                            path = a.Path, root = a.Root, bundleId = a.BundleId, destination = a.Destination,
                            expected = a.Expected, modifiedNs = a.ModifiedNs, domain = a.Domain, identifier = a.Identifier ?? ""
                        }, current, ct);
                        var spool = Path.Combine(Path.GetTempPath(), $"Mirract-{Guid.NewGuid():N}.upload");
                        try
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeout.CancelAfter(TimeSpan.FromSeconds(90));
                            await using (var file = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                            {
                                await c.Request.Body.CopyToAsync(file, timeout.Token);
                                if (file.Length != c.Request.ContentLength)
                                    throw new AutomationException("INVALID_REQUEST", "Incomplete file upload.", 400);
                            }
                            if (!current()) throw new OperationCanceledException();
                            return await target.DeviceHub!(action, new
                            {
                                path = a.Path, root = a.Root, bundleId = a.BundleId, expected = a.Expected, sourcePath = spool
                            }, current, ct);
                        }
                        finally { File.Delete(spool); }
                    }, c.RequestAborted));
            });
        }
    }
}
