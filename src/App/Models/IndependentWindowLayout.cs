using System.Text.Json.Serialization;

namespace IPhoneMirror.App.Models;

internal sealed record IndependentWindowLayout(int? X = null, int? Y = null,
    int? Width = null, int? Height = null, bool Fixed = false, bool RemoveCorners = false)
{
    // Older history entries only recorded the outer bounds.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HadPhoneFrame { get; init; }

    // Read the positive spelling used by the PR build. Only RemoveCorners
    // is written, so existing installations keep their preset format.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CornersEnabled
    {
        get => null;
        init { if (value.HasValue) RemoveCorners = !value.Value; }
    }

    internal bool HasPosition => X.HasValue && Y.HasValue;
    internal bool HasSize => Width.HasValue && Height.HasValue;
    internal bool IsEmpty => !HasPosition && !HasSize && !Fixed && !RemoveCorners;
    internal bool IsValid =>
        X.HasValue == Y.HasValue && Width.HasValue == Height.HasValue &&
        X is null or (>= -1_000_000 and <= 1_000_000) &&
        Y is null or (>= -1_000_000 and <= 1_000_000) &&
        Width is null or (>= 96 and <= 32767) && Height is null or (>= 96 and <= 32767);
}

internal sealed record IndependentWindowStyle(double Opacity = 1, bool OpaqueOnHover = false,
    bool ClickThrough = false);

internal enum IndependentWindowLayoutMode { Automatic, Last, Preset, Custom }

internal sealed record IndependentWindowLayoutHistory(bool UseLastLayout = false,
    IndependentWindowLayout? LastLayout = null, IndependentWindowLayoutMode? Mode = null,
    IndependentWindowLayout? CustomLayout = null, bool? AutoFix = null);
