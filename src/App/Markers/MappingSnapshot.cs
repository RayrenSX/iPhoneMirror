using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Markers;

// A portable profile never carries permission to start forwarding input.
internal sealed record MappingSnapshot(KeyboardMappingEntry[] Mappings, GameMappingSettings Game, bool SuppressOriginalKey)
{
    internal static MappingSnapshot From(KeyboardMappingSettings settings) =>
        new([.. settings.Mappings], settings.Game, settings.SuppressOriginalKey);

    internal MappingSnapshot Copy() => this with { Mappings = [.. Mappings] };

    internal bool Valid => Game is { IsValid: true } && Mappings is { Length: <= 256 } &&
        Mappings.All(m => m != null && m.Id != Guid.Empty && m.Validate() == null &&
            double.IsFinite(m.EndX) && double.IsFinite(m.EndY) && double.IsFinite(m.Distance)) &&
        Mappings.DistinctBy(m => m.Id).Count() == Mappings.Length &&
        !Mappings.Where((entry, index) => Mappings.Take(index).Any(m => m.Key!.SamePhysicalKey(entry.Key!))).Any();

    internal KeyboardMappingSettings Paused() => new()
    {
        Mappings = [.. Mappings], Game = Game, SuppressOriginalKey = SuppressOriginalKey
    };
}

internal static class MappingMarkers
{
    // Coordinates in the overlay are always preview-relative. Re-project
    // linked points from their original space whenever the surface changes.
    internal static void Project(GameProfile profile, KeyboardMappingSettings settings, MappingPreviewSurface? surface)
    {
        var markers = profile.Markers;
        var entries = settings.Mappings.ToDictionary(m => m.Id);
        var seen = new HashSet<Guid>();
        var gameTargets = new HashSet<string>();
        markers.RemoveAll(m => m.BindingId is { } id ? !entries.ContainsKey(id) || !seen.Add(id) :
            m.GameTarget is { } target && (target is not ("stick" or "look") || !gameTargets.Add(target)));
        foreach (var marker in markers) marker.ProjectGuide(surface);
        foreach (var entry in settings.Mappings)
        {
            var marker = markers.FirstOrDefault(m => m.BindingId == entry.Id);
            if (marker == null)
            {
                marker = Marker.AtPoint(entry.X, entry.Y);
                marker.BindingId = entry.Id;
                markers.Add(marker);
            }
            marker.Label = KeyboardMappingKeys.Display(entry.Key);
            var point = entry.DeviceCoordinates && surface != null ? surface.ToPreview(entry.X, entry.Y) : (entry.X, entry.Y);
            marker.XRatio = (float)point.Item1;
            marker.YRatio = (float)point.Item2;
        }
        var game = settings.Game;
        if (!game.Enabled) return;
        foreach (bool stick in new[] { true, false })
        {
            var target = stick ? "stick" : "look";
            var marker = markers.FirstOrDefault(m => m.GameTarget == target);
            if (marker == null)
            {
                marker = new Marker { GameTarget = target, Type = stick ? MarkerType.JOYSTICK : MarkerType.CIRCLE };
                markers.Add(marker);
            }
            marker.Label = stick ? "WASD" : "F2";
            marker.XRatio = (stick ? game.StickX : game.LookX) / 100f;
            marker.YRatio = (stick ? game.StickY : game.LookY) / 100f;
        }
    }

    internal static string? ApplyPositions(KeyboardMappingSettings next, IReadOnlyList<Marker> markers, MappingPreviewSurface? surface)
    {
        foreach (var marker in markers)
        {
            if (!marker.Linked)
            {
                marker.UpdateGuidePosition(surface);
                continue;
            }
            if (marker.GameTarget is { } target)
            {
                bool stick = target == "stick";
                int Percent(float ratio) => Math.Clamp((int)Math.Round(ratio * 100), stick ? 2 : 10, stick ? 98 : 90);
                int x = Percent(marker.XRatio), y = Percent(marker.YRatio);
                next.Game = stick ? next.Game with { StickX = x, StickY = y } : next.Game with { LookX = x, LookY = y };
                marker.XRatio = x / 100f;
                marker.YRatio = y / 100f;
                continue;
            }
            int index = next.Mappings.FindIndex(entry => entry.Id == marker.BindingId);
            if (index < 0) continue;
            var old = next.Mappings[index];
            var (nx, ny) = old.DeviceCoordinates && surface != null
                ? surface.ToDevice(marker.XRatio, marker.YRatio) : ((double)marker.XRatio, (double)marker.YRatio);
            if (Math.Abs(nx - old.X) < .000001 && Math.Abs(ny - old.Y) < .000001) continue;
            var moved = old with { X = nx, Y = ny };
            if (old.IsSwipe && (!old.IsDirectional || old.DeviceCoordinates))
                moved = moved with { EndX = old.EndX + nx - old.X, EndY = old.EndY + ny - old.Y };
            if (moved.Validate() is { } error) return error;
            next.Mappings[index] = moved;
        }
        return null;
    }
}
