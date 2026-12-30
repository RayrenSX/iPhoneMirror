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

    public Marker Copy() => new()
    {
        Id = Id,
        BindingId = BindingId,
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
        InnerRatio = Math.Clamp(InnerRatio ?? .45f, .05f, .9f);
        if (Label.Length > 128) Label = Label[..(char.IsHighSurrogate(Label[127]) ? 127 : 128)];
        return this;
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

internal sealed class MarkerListRow(string id, string title, float opacity) : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; } = id;
    public string DisplayName => $"{title}    ·    {opacity:P0}";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    internal void UpdateOpacity(float value)
    {
        opacity = value;
        PropertyChanged?.Invoke(this, new(nameof(DisplayName)));
    }
}
