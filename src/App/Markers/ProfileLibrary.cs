using System.IO;
using IPhoneMirror.App.Services;
using System.Text.Json;
using System.Text.Json.Serialization;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal sealed class ProfileLibrary
{
    public List<GameProfile> Profiles { get; set; } = [];
    public string ActiveId { get; set; } = "";
    [JsonIgnore] public bool Locked { get; set; } = true;
    public ShortcutBindings Shortcuts { get; set; } = new();
    // The inactive editor still needs a model while the library is empty.
    // Never persist that draft or include it in the profile count.
    private readonly GameProfile _empty = new();
    [JsonIgnore] public GameProfile Current => Profiles.Count == 0 ? _empty : Profiles.First(p => p.Id == ActiveId);

    internal ProfileLibrary Copy() => new()
    {
        Profiles = Profiles.Select(profile => profile.Copy()).ToList(),
        Shortcuts = Shortcuts, ActiveId = ActiveId, Locked = Locked
    };

    internal GameProfile Add(GameProfile profile)
    {
        var name = string.IsNullOrWhiteSpace(profile.Name) ? L.Get("MarkerLayout") : profile.Name.Trim();
        var unique = name;
        for (var n = 2; Profiles.Any(p => string.Equals(p.Name, unique, StringComparison.OrdinalIgnoreCase)); n++) unique = $"{name} ({n})";
        profile.Name = unique;
        if (string.IsNullOrWhiteSpace(profile.Id) || Profiles.Any(p => p.Id == profile.Id)) profile.Id = Guid.NewGuid().ToString();
        Profiles.Add(profile);
        ActiveId = profile.Id;
        return profile;
    }
}

internal sealed class ProfileStore(string directory)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    internal string LibraryPath => Path.Combine(directory, "profiles.json");

    // Read the previous marker-only file once. Future writes go through the
    // application's normal atomic settings transaction, never through this file.
    internal ProfileLibrary Load(KeyboardMappingSettings settings)
    {
        var lib = settings.ProfileLibrary is { } data ? data.Deserialize<ProfileLibrary>(Json) :
            File.Exists(LibraryPath) ? JsonSerializer.Deserialize<ProfileLibrary>(File.ReadAllText(LibraryPath), Json) :
            new ProfileLibrary();
        if (lib?.Profiles == null) throw new InvalidDataException(L.Get("MarkerInvalid"));
        if (lib.Shortcuts?.IsValid != true) lib.Shortcuts = new();
        if (lib.Profiles.Count == 0)
        {
            // Only a deliberate empty list represents deletion of the last profile.
            // A missing list may be damaged data and must not be overwritten.
            if (settings.ProfileLibrary is { } stored &&
                (!stored.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array))
                throw new InvalidDataException(L.Get("MarkerInvalid"));
            if (settings.Enabled || settings.SuppressOriginalKey || settings.Mappings.Count != 0 ||
                settings.HadInvalidEntries || settings.Game != new GameMappingSettings())
                lib.Add(new GameProfile { Name = L.Get("MappingDefault"), Controls = MappingSnapshot.From(settings) });
            return lib;
        }
        var ids = new HashSet<string>();
        foreach (var profile in lib.Profiles)
        {
            Sanitize(profile);
            if (string.IsNullOrWhiteSpace(profile.Id) || !ids.Add(profile.Id)) profile.Id = Guid.NewGuid().ToString();
        }
        if (!lib.Profiles.Any(p => p.Id == lib.ActiveId)) lib.ActiveId = lib.Profiles[0].Id;
        lib.Current.Controls = MappingSnapshot.From(settings);
        return lib;
    }

    internal static GameProfile? ForDisplay(KeyboardMappingSettings settings)
    {
        if (settings.ProfileLibrary is not { } data) return null;
        try
        {
            var library = data.Deserialize<ProfileLibrary>(Json);
            var profile = library?.Profiles?.FirstOrDefault(p => p?.Id == library.ActiveId);
            if (profile == null || (!profile.UseMarkerStyles && profile.ShowMarkers)) return null;
            Sanitize(profile);
            return profile;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    internal static JsonElement Snapshot(ProfileLibrary library)
    {
        var saved = library.Copy();
        // The current bindings are already present in KeyboardMappingSettings.
        saved.Current.Controls = null;
        return JsonSerializer.SerializeToElement(saved, Json);
    }

    public static List<GameProfile> Parse(string source)
    {
        using var json = JsonDocument.Parse(source);
        var root = json.RootElement;
        var entries = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("profiles", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToArray() : [root];
        if (entries.Length == 0) throw new InvalidDataException(L.Get("MarkerInvalid"));
        var result = new List<GameProfile>();
        foreach (var item in entries)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                (item.TryGetProperty("markers", out var markers) && markers.ValueKind != JsonValueKind.Array))
                throw new InvalidDataException(L.Get("MarkerInvalid"));
            var profile = item.Deserialize<GameProfile>(Json)!;
            if (!item.TryGetProperty("screenshotOverallOpacity", out _)) profile.ScreenshotOverallOpacity = profile.OverallOpacity;
            Sanitize(profile);
            if (profile.Controls == null) profile.UseMarkerStyles = true;
            result.Add(profile);
        }
        return result;
    }

    private static void Sanitize(GameProfile p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.Name) || !float.IsFinite(p.OverallOpacity) ||
            !float.IsFinite(p.ScreenshotOverallOpacity ?? 1) || !float.IsFinite(p.AppleVerticalOffsetRatio))
            throw new InvalidDataException(L.Get("MarkerInvalid"));
        p.Markers ??= [];
        if (p.Controls is { } controls && !controls.Valid) throw new InvalidDataException(L.Get("MarkerInvalid"));
        var ids = new HashSet<string>();
        foreach (var marker in p.Markers)
        {
            if (marker == null || !Enum.IsDefined(marker.Type) || !Enum.IsDefined(marker.StrokeStyle) ||
                !float.IsFinite(marker.CornerRadiusRatio ?? 0)) throw new InvalidDataException(L.Get("MarkerInvalid"));
            if (marker.BindingId != null && marker.GameTarget != null) throw new InvalidDataException(L.Get("MarkerInvalid"));
            marker.Sanitize();
            if (!ids.Add(marker.Id)) marker.Id = Guid.NewGuid().ToString();
        }
        p.ScreenshotOverallOpacity = Math.Clamp(p.ScreenshotOverallOpacity ?? p.OverallOpacity, 0, 1);
    }
}
