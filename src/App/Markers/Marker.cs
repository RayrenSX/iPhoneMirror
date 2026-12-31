using System.Text.Json.Serialization;
using IPhoneMirror.App.Services;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

[JsonConverter(typeof(JsonStringEnumConverter<MarkerType>))]
internal enum MarkerType
{
    CIRCLE,
    RECT,
    JOYSTICK
}

[JsonConverter(typeof(JsonStringEnumConverter<MarkerStrokeStyle>))]
internal enum MarkerStrokeStyle
{
    DASHED,
    SOLID
}

internal sealed class DashStyleData
{
    public float DashLengthDp { get; set; } = 6f;
    public float GapLengthDp { get; set; } = 4f;

    public DashStyleData Copy() => new() { DashLengthDp = DashLengthDp, GapLengthDp = GapLengthDp };
}

/// <summary>与 Android GameProfile/Marker 字段同名，便于直接导入、导出手机端 JSON。</summary>
internal sealed class Marker
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public Guid? BindingId { get; set; }
    public GuideGesture? Gesture { get; set; }
    public string? GuideLabel { get; set; }
    // Only real mirrors have a device coordinate system. Legacy guides and
    // offline practice points keep their original preview-relative semantics.
    public GuideGeometry? DeviceGuide { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticLabel { get; set; }
    public string? GameTarget { get; set; }
    [JsonIgnore] internal bool Linked => BindingId != null || GameTarget != null;
    public MarkerType Type { get; set; } = MarkerType.CIRCLE;
    public string Label { get; set; } = L.Get("MarkerDefault");
    public float XRatio { get; set; } = 0.5f;
    public float YRatio { get; set; } = 0.5f;
    public float WRatio { get; set; } = 0.12f;
    public float HRatio { get; set; } = 0.12f;
    public float? CornerRadiusRatio { get; set; }
    public float? InnerRatio { get; set; } = 0.45f;
    public float? InnerOffsetXRatio { get; set; } = 0f;
    public float? InnerOffsetYRatio { get; set; } = 0f;
    public string ColorHex { get; set; } = "#61FA7A";
    public float StrokeWidthDp { get; set; } = 2.5f;
    public DashStyleData DashStyle { get; set; } = new();
    public MarkerStrokeStyle StrokeStyle { get; set; } = MarkerStrokeStyle.DASHED;
    public bool ShowResizeHandles { get; set; } = true;
    public float Opacity { get; set; } = 1f;

    internal static Marker AtPoint(double x, double y) => new()
    {
        XRatio = (float)x, YRatio = (float)y, WRatio = .085f, HRatio = .085f, ColorHex = "#69B1F8"
    };

    internal void ProjectGuide(MappingPreviewSurface? surface)
    {
        if (Linked || DeviceGuide is not { } device) return;
        var (x, y) = surface?.ToPreview(device.X, device.Y) ?? (device.X, device.Y);
        XRatio = (float)x;
        YRatio = (float)y;
        if (Gesture is not { IsSwipe: true } g) return;
        var (ex, ey) = surface?.ToPreview(device.EndX, device.EndY) ?? (device.EndX, device.EndY);
        Gesture = g with { Dx = ex - x, Dy = ey - y };
    }

    internal void UpdateGuidePosition(MappingPreviewSurface? surface)
    {
        if (Linked || DeviceGuide is not { } device) return;
        var (x, y) = surface?.ToDevice(XRatio, YRatio) ?? ((double)XRatio, (double)YRatio);
        if (Math.Abs(x - device.X) < .000001 && Math.Abs(y - device.Y) < .000001) return;
        var (px, py) = Gesture is { IsSwipe: true } gesture ? gesture.End(this) : ((double)XRatio, (double)YRatio);
        var (ex, ey) = surface?.ToDevice(px, py) ?? (px, py);
        DeviceGuide = new(x, y, ex, ey);
    }

    internal KeyboardMappingEntry Draft(MappingPreviewSurface? surface)
    {
        if (DeviceGuide is { } device)
        {
            var gesture = Gesture ?? new GuideGesture(MappedTouchAction.Tap);
            return new KeyboardMappingEntry
            {
                X = device.X, Y = device.Y, EndX = device.EndX, EndY = device.EndY, DeviceCoordinates = true,
                Action = gesture.Action, DurationMs = gesture.DurationMs, IntervalMs = gesture.IntervalMs, Distance = gesture.Distance
            };
        }
        var (x, y) = surface?.ToDevice(XRatio, YRatio) ?? ((double)XRatio, (double)YRatio);
        var draft = new KeyboardMappingEntry { X = x, Y = y, DeviceCoordinates = surface != null };
        if (Gesture is not { } g) return draft;
        var end = g.End(this);
        var (ex, ey) = surface?.ToDevice(end.X, end.Y) ?? end;
        return draft with { Action = g.Action, DurationMs = g.DurationMs, IntervalMs = g.IntervalMs,
            Distance = g.Distance, EndX = ex, EndY = ey };
    }

    public Marker Copy() => new()
    {
        Id = Id,
        BindingId = BindingId,
        Gesture = Gesture,
        GuideLabel = GuideLabel,
        AutomaticLabel = AutomaticLabel,
        DeviceGuide = DeviceGuide,
        GameTarget = GameTarget,
        Type = Type,
        Label = Label,
        XRatio = XRatio,
        YRatio = YRatio,
        WRatio = WRatio,
        HRatio = HRatio,
        CornerRadiusRatio = CornerRadiusRatio,
        InnerRatio = InnerRatio,
        InnerOffsetXRatio = InnerOffsetXRatio,
        InnerOffsetYRatio = InnerOffsetYRatio,
        ColorHex = ColorHex,
        StrokeWidthDp = StrokeWidthDp,
        DashStyle = DashStyle.Copy(),
        StrokeStyle = StrokeStyle,
        ShowResizeHandles = ShowResizeHandles,
        Opacity = Opacity
    };

    public Marker Sanitize()
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(ColorHex ?? "", "^#[0-9a-fA-F]{6}$"))
            ColorHex = "#61FA7A";
        XRatio = Math.Clamp(XRatio, -0.5f, 1.5f);
        YRatio = Math.Clamp(YRatio, -0.5f, 1.5f);
        WRatio = Math.Clamp(WRatio, 0.02f, 1f);
        HRatio = Math.Clamp(HRatio, 0.02f, 1f);
        StrokeWidthDp = Math.Clamp(StrokeWidthDp, 1f, 6f);
        Opacity = Math.Clamp(Opacity, 0f, 1f);
        DashStyle ??= new DashStyleData();
        DashStyle.DashLengthDp = Math.Clamp(DashStyle.DashLengthDp, 1f, 40f);
        DashStyle.GapLengthDp = Math.Clamp(DashStyle.GapLengthDp, 1f, 40f);
        InnerOffsetXRatio = Math.Clamp(InnerOffsetXRatio ?? 0, -1, 1);
        InnerOffsetYRatio = Math.Clamp(InnerOffsetYRatio ?? 0, -1, 1);
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString();
        Label ??= "";
        if (GuideLabel?.Length > 128) GuideLabel = null;
        if (Linked || Gesture is { IsValid: false }) Gesture = null;
        if (Linked || DeviceGuide is { IsValid: false }) DeviceGuide = null;
        InnerRatio = Math.Clamp(InnerRatio ?? .45f, .05f, .9f);
        if (Label.Length > 128) Label = Label[..(char.IsHighSurrogate(Label[127]) ? 127 : 128)];
        return this;
    }
}

internal sealed record GuideGeometry(double X, double Y, double EndX, double EndY)
{
    internal bool IsValid => X is >= 0 and <= 1 && Y is >= 0 and <= 1 &&
        EndX is >= 0 and <= 1 && EndY is >= 0 and <= 1;

    internal static GuideGeometry? From(KeyboardMappingEntry entry)
    {
        if (!entry.DeviceCoordinates) return null;
        var (ex, ey) = entry.IsSwipe ? entry.EndPoint : (entry.X, entry.Y);
        return new(entry.X, entry.Y, ex, ey);
    }
}

// A guide can remember a gesture, but never a key or permission to send input.
// Store the swipe relative to its marker so moving the guide moves the path.
internal sealed record GuideGesture(MappedTouchAction Action, double Dx = 0, double Dy = 0,
    int DurationMs = 400, int IntervalMs = 100, double Distance = .25)
{
    internal bool IsSwipe => Action is >= MappedTouchAction.Swipe and <= MappedTouchAction.SwipeRight;
    internal bool IsValid => Enum.IsDefined(Action) && Math.Abs(Dx) <= 1 && Math.Abs(Dy) <= 1 &&
        DurationMs is >= 50 and <= 10000 && IntervalMs is >= 40 and <= 1000 && Distance is > 0 and <= 1;

    internal (double X, double Y) End(Marker marker) =>
        (Math.Clamp(marker.XRatio + Dx, 0, 1), Math.Clamp(marker.YRatio + Dy, 0, 1));

    internal static GuideGesture? From(KeyboardMappingEntry entry, MappingPreviewSurface? surface)
    {
        if (entry.Action == MappedTouchAction.Tap) return null;
        var (x, y) = (entry.X, entry.Y);
        var (ex, ey) = entry.EndPoint;
        if (entry.DeviceCoordinates && surface != null)
        {
            (x, y) = surface.ToPreview(x, y);
            (ex, ey) = surface.ToPreview(ex, ey);
        }
        return new(entry.Action, entry.IsSwipe ? ex - x : 0, entry.IsSwipe ? ey - y : 0,
            entry.DurationMs, entry.IntervalMs, entry.Distance);
    }
}

internal sealed class GameProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = L.Get("MarkerLayout");
    public bool UseMarkerStyles { get; set; }
    public bool ShowMarkers { get; set; } = true;
    public MappingSnapshot? Controls { get; set; }
    public string PackageName { get; set; } = "";
    public int ReferenceWidthPx { get; set; }
    public int ReferenceHeightPx { get; set; }
    public float AppleVerticalOffsetRatio { get; set; }
    public List<Marker> Markers { get; set; } = [];
    public float OverallOpacity { get; set; } = 1f;
    public float? ScreenshotOverallOpacity { get; set; } = 1f;

    internal IEnumerable<Marker> VisibleMarkers(bool gameEnabled) =>
        Markers.Where(marker => gameEnabled || marker.GameTarget == null);

    internal void StoreCanvas(IEnumerable<Marker> canvas, bool gameEnabled)
    {
        var next = canvas.Select(m => m.Copy()).ToList();
        if (!gameEnabled) next.AddRange(Markers.Where(m => m.GameTarget != null));
        Markers = next;
    }

    public GameProfile Copy() => new()
    {
        Id = Id,
        Name = Name,
        UseMarkerStyles = UseMarkerStyles,
        ShowMarkers = ShowMarkers,
        Controls = Controls?.Copy(),
        PackageName = PackageName,
        ReferenceWidthPx = ReferenceWidthPx,
        ReferenceHeightPx = ReferenceHeightPx,
        AppleVerticalOffsetRatio = AppleVerticalOffsetRatio,
        Markers = Markers.Select(marker => marker.Copy()).ToList(),
        OverallOpacity = OverallOpacity,
        ScreenshotOverallOpacity = ScreenshotOverallOpacity
    };
}

internal sealed record MarkerListRow(string Id, string Title, string Detail, Windows.KeyboardMappingRow? Binding, bool IsGame)
{
    public string FieldName => Title + " · " + L.Get(Binding == null ? "MappingBind" : "MappingRekey");
    public string ClearName => L.Get("MappingClearKey") + " · " + Title;
}
