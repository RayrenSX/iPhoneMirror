using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services.Automation;

internal sealed record AutomationCapabilities(bool Tap, bool LongPress, bool TouchDown, bool TouchMove, bool TouchUp,
    bool Swipe, bool TouchPath, bool Keyboard, bool TextInput, bool ClipboardRead, bool ClipboardWrite,
    bool Screenshot, int MaxTouchPoints)
{
    public bool Shortcuts { get; init; }
    public bool ClipboardImage { get; init; }
    public bool TouchBatch => MaxTouchPoints > 1;
}
internal sealed record AutomationGeometry(uint Width, uint Height, string Version,
    string CoordinateSpace = "capturePixels")
{
    public int? OrientationTurns { get; init; }
    internal static int? ValidTurns(uint width, uint height, int? turns) =>
        width > 0 && height > 0 && turns is >= 0 and <= 3 && width != height &&
        ((turns & 1) != 0) == (width > height) ? turns : null;

    internal bool Matches((uint Width, uint Height, int? Turns) frame) =>
        Width == frame.Width && Height == frame.Height && OrientationTurns == ValidTurns(Width, Height, frame.Turns);
    public string Orientation => Width == 0 || Height == 0 || Width == Height ? "unknown" :
        Width > Height ? "landscape" : "portrait";
}
internal sealed record AutomationScreenshot(byte[] Png, AutomationGeometry Geometry)
{
    internal const string GeometryHeader = "X-Screenshot-Geometry-Version";
}
internal sealed record AutomationScreenshotTarget(string SourceId, bool Online, object? SessionIdentity,
    Func<CancellationToken, Task<VideoFrame?>> Capture, Func<bool> Active,
    Func<VideoFrame, AutomationGeometry?> GetCurrentGeometry);
internal sealed record AutomationDevice(string Id, string Name, string? Model, string? IosVersion,
    string Connection, bool Online, bool ControlAvailable, Guid? BindingProfileId,
    string? ControlTransport, bool Capturing, AutomationGeometry Geometry, AutomationCapabilities Capabilities);
internal sealed record AutomationTarget(AutomationDevice Device, string SourceId, string PhysicalId,
    Func<bool?> CheckCurrent, Func<Func<bool>, TouchBatchRoute?> TouchRoute, DirectKeyboardRoute? KeyboardRoute,
    Func<string, string?, CancellationToken, Task<string?>>? Clipboard)
{
    // A busy capture can temporarily withhold geometry. Input requires a verified match.
    internal bool IsCurrent() => CheckCurrent() == true;
    internal Func<bool>? HardwareBusy { get; init; }
    internal Func<bool>? SessionCurrent { get; init; }
    internal Func<string, object?, Func<bool>, CancellationToken, Task<System.Text.Json.JsonElement>>? DeviceHub { get; init; }
}

// Adapts the application's existing managers. It must never discover/connect a
// second device or switch the selected UI device to satisfy an HTTP request.
internal interface IAutomationBackend
{
    Task<IReadOnlyList<AutomationDevice>> GetDevicesAsync(CancellationToken cancellation);
    Task<AutomationTarget> ResolveAsync(string id, CancellationToken cancellation);
    Task<AutomationScreenshotTarget> ResolveScreenshotAsync(string id, CancellationToken cancellation);
    Task<bool> IsHumanInputBusyAsync(string physicalId, CancellationToken cancellation);
    Task ReserveAsync(string physicalId, Action reserve, CancellationToken cancellation);
}

internal sealed record AutomationPoint(double? X, double? Y);
internal sealed record AutomationTouch(string? Action, string? TouchId = null, double? X = null, double? Y = null);
internal sealed record AutomationTouchBatch(AutomationTouch[]? Touches, string? GeometryVersion);
internal sealed record AutomationInput
{
    public double? X { get; init; }
    public double? Y { get; init; }
    public double? X1 { get; init; }
    public double? Y1 { get; init; }
    public double? X2 { get; init; }
    public double? Y2 { get; init; }
    public double? Duration { get; init; }
    public AutomationPoint[]? Points { get; init; }
    public string[]? Keys { get; init; }
    public string? Shortcut { get; init; }
    public double? Radius { get; init; }
    public double? Scale { get; init; }
    public double? Degrees { get; init; }
    public double? Dx { get; init; }
    public double? Dy { get; init; }
    public string? Key { get; init; }
    public string? Text { get; init; }
    public string? TouchId { get; init; }
    internal AutomationTouch[]? Touches { get; init; }
    public string? GeometryVersion { get; init; }
}

internal static class AutomationDeviceId
{
    internal static string Encode(string source) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(source))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
