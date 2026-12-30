using System.IO;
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
    [JsonIgnore] public GameProfile Current => Profiles.First(p => p.Id == ActiveId);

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

    internal void Duplicate()
    {
        var copy = Current.Copy();
        copy.Name = L.Format("MarkerDuplicateName", copy.Name);
        copy.Id = Guid.NewGuid().ToString();
        foreach (var marker in copy.Markers) marker.Id = Guid.NewGuid().ToString();
        Add(copy);
    }

    internal void RemoveCurrent()
    {
        if (Profiles.Count <= 1) throw new InvalidOperationException(L.Get("MarkerInvalid"));
        var index = Profiles.IndexOf(Current);
        Profiles.RemoveAt(index);
        ActiveId = Profiles[Math.Min(index, Profiles.Count - 1)].Id;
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
    private bool _writable = true;
    private DateTime? _stamp;

    public ProfileLibrary Load()
    {
        var lib = new ProfileLibrary();
        try
        {
            if (File.Exists(LibraryPath))
            {
                _stamp = File.GetLastWriteTimeUtc(LibraryPath);
                lib = JsonSerializer.Deserialize<ProfileLibrary>(File.ReadAllText(LibraryPath), Json) ?? throw new InvalidDataException(L.Get("MarkerInvalid"));
                if (lib.Profiles is not { Count: > 0 }) throw new InvalidDataException(L.Get("MarkerInvalid"));
                var ids = new HashSet<string>();
                foreach (var p in lib.Profiles)
                {
                    Sanitize(p);
                    if (string.IsNullOrWhiteSpace(p.Id) || !ids.Add(p.Id)) p.Id = Guid.NewGuid().ToString();
                }
                if (!lib.Profiles.Any(p => p.Id == lib.ActiveId)) lib.ActiveId = lib.Profiles[0].Id;
            }
            else lib.Add(new GameProfile { Name = L.Get("MarkerLayout") + " 1" });
            if (lib.Shortcuts?.IsValid != true) lib.Shortcuts = new();
            return lib;
        }
        catch { _writable = false; throw; }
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
            Sanitize(profile); result.Add(profile);
        }
        return result;
    }

    private static void Sanitize(GameProfile p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.Name)) throw new InvalidDataException(L.Get("MarkerInvalid"));
        p.Markers ??= [];
        var ids = new HashSet<string>();
        foreach (var marker in p.Markers)
        {
            if (marker == null || !Enum.IsDefined(marker.Type) || !Enum.IsDefined(marker.StrokeStyle)) throw new InvalidDataException(L.Get("MarkerInvalid"));
            marker.Sanitize();
            if (!ids.Add(marker.Id)) marker.Id = Guid.NewGuid().ToString();
        }
        p.ScreenshotOverallOpacity = Math.Clamp(p.ScreenshotOverallOpacity ?? p.OverallOpacity, 0, 1);
    }

    public void Save(ProfileLibrary lib)
    {
        if (!_writable) throw new IOException(L.Get("MarkerConflict"));
        if ((File.Exists(LibraryPath) ? File.GetLastWriteTimeUtc(LibraryPath) : (DateTime?)null) != _stamp)
            throw new IOException(L.Get("MarkerConflict"));
        AtomicWrite(LibraryPath, JsonSerializer.Serialize(lib, Json));
        _stamp = File.GetLastWriteTimeUtc(LibraryPath);
    }

    public static void AtomicWrite(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, json); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
