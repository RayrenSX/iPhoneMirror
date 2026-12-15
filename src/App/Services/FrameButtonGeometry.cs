using System.Windows;

namespace IPhoneMirror.App.Services;

internal enum FrameKey { Mute, VolumeUp, VolumeDown, LockScreen }
internal enum FrameEdge { Top, Right, Bottom, Left }
internal readonly record struct FrameButton(FrameKey Key, FrameEdge Edge, Rect Bounds)
{
    // Key describes the on-screen action. Indigo can emulate a physical
    // rocker position, which iPadOS then interprets in the device orientation.
    internal FrameKey DeviceKey { get; init; } = Key;

    // Only always-dynamic iPads. Older models can use fixed buttons and
    // some share their artwork with newer models, so check the actual target.
    // https://support.apple.com/102354
    internal FrameKey KeyForTransport(string transport, string? productType) =>
        transport is "WiredDirect" or "WirelessDirect" && productType is
            "iPad13,16" or "iPad13,17" or "iPad13,18" or "iPad13,19" or
            "iPad14,1" or "iPad14,2" or "iPad14,3" or "iPad14,4" or "iPad14,5" or "iPad14,6" or
            "iPad14,8" or "iPad14,9" or "iPad14,10" or "iPad14,11" or
            "iPad15,3" or "iPad15,4" or "iPad15,5" or "iPad15,6" or "iPad15,7" or "iPad15,8" or
            "iPad16,1" or "iPad16,2" or "iPad16,3" or "iPad16,4" or "iPad16,5" or "iPad16,6" or
            "iPad16,8" or "iPad16,9" or "iPad16,10" or "iPad16,11" or
            "iPad17,1" or "iPad17,2" or "iPad17,3" or "iPad17,4"
            ? DeviceKey : Key;
}

internal static class FrameButtonGeometry
{
    // Scan the alpha silhouette once while the active finish is being decoded.
    // Different colors of the same model can have different transparent margins.
    internal static FrameButton[] Detect(DeviceFrameProfile frame, byte[] pixels)
    {
        int w = frame.FrameWidth, h = frame.FrameHeight;
        var buttons = new List<FrameButton>(4);
        var tablet = frame.Id.StartsWith("ipad", StringComparison.Ordinal);
        var duo = frame.Id.StartsWith("iphone-duo", StringComparison.Ordinal);
        if (!tablet) Scan(FrameEdge.Left);
        Scan(FrameEdge.Right);
        Scan(FrameEdge.Top);
        return buttons.ToArray();

        void Scan(FrameEdge edge)
        {
            bool top = edge == FrameEdge.Top;
            int length = top ? w : h;
            int limit = top ? frame.ScreenY : edge == FrameEdge.Left ? frame.ScreenX : w - frame.ScreenX - frame.ScreenWidth;
            bool Solid(int at, int depth)
            {
                var index = top ? depth * w + at : at * w + (edge == FrameEdge.Left ? depth : w - depth - 1);
                return pixels[4 * index + 3] >= 128;
            }
            int Depth(int at)
            {
                int d = 0;
                while (d < limit && !Solid(at, d)) ++d;
                return d;
            }

            // Median avoids seams and keys crossing the middle of an edge.
            Span<int> samples = stackalloc int[9];
            for (int n = 0; n < samples.Length; ++n) samples[n] = Depth(length * (n + 6) / 20);
            samples.Sort();
            int rim = samples[4];
            if (rim < 2 || rim >= limit) return;
            var spans = new List<Rect>(3);
            for (int i = 0; i < length;)
            {
                if (Depth(i) >= rim - 1) { ++i; continue; }
                int start = i++;
                while (i < length && Depth(i) < rim - 1) ++i;
                int size = i - start;
                if (size < length / 70 || size > length / 5) continue;
                int outside = Depth(start + size / 2);
                spans.Add(top ? new Rect(start, outside, size, rim - outside) :
                    new Rect(edge == FrameEdge.Left ? outside : w - rim, start, rim - outside, size));
            }

            void Add(FrameKey key, Rect rect) => buttons.Add(new(key, edge, rect));
            if (top && duo && spans.Count == 2 && frame.Id.Contains("inner", StringComparison.Ordinal))
            {
                Add(FrameKey.LockScreen, spans[0]);
                return;
            }
            if (top && spans.Count is 1 or 3)
            {
                Add(FrameKey.LockScreen, spans[^1]);
                spans.RemoveAt(spans.Count - 1);
            }
            if (edge == FrameEdge.Right && !tablet)
            {
                if (spans.Count == 1) Add(FrameKey.LockScreen, spans[0]);
                return;
            }
            if (spans.Count == 0) return;
            // Early iPhones and iPads draw a single rocker below a mute switch.
            if (spans.Count == 2 && spans[1].Height > 2 * spans[0].Height)
            {
                var r = spans[1];
                spans[1] = new Rect(r.X, r.Y, r.Width, r.Height / 2);
                spans.Add(new Rect(r.X, r.Y + r.Height / 2, r.Width, r.Height / 2));
            }
            if (spans.Count is not (2 or 3)) return;
            if (spans.Count == 3) Add(FrameKey.Mute, spans[0]);
            Add(top ? FrameKey.VolumeDown : FrameKey.VolumeUp, spans[^2]);
            Add(top ? FrameKey.VolumeUp : FrameKey.VolumeDown, spans[^1]);
        }
    }

    internal static FrameButton? Hit(DeviceFrameProfile frame, int turns, int width, int height,
        double x, double y, double scale, int windowTurns = 0)
    {
        var outer = PhoneFrameGeometry.ArtworkBounds(frame, turns, width, height);
        if (outer.IsEmpty || x < -8 * scale || y < 0 || x >= width || y >= height ||
            PhoneFrameGeometry.ScreenBounds(frame, turns, width, height).Contains(x, y)) return null;
        foreach (var button in frame.Buttons)
        {
            var r = button.Bounds;
            double u = r.X / frame.FrameWidth, v = r.Y / frame.FrameHeight;
            double w = r.Width / frame.FrameWidth, h = r.Height / frame.FrameHeight;
            for (var n = 0; n < (turns & 3); ++n) (u, v, w, h) = (1 - v - h, u, h, w);
            var edge = (FrameEdge)(((int)button.Edge + turns) & 3);
            var bounds = new Rect(outer.X + u * outer.Width, outer.Y + v * outer.Height, w * outer.Width, h * outer.Height);
            // Widen only across the rim. Preserve the gaps between nearby buttons.
            bool vertical = edge is FrameEdge.Left or FrameEdge.Right;
            if (vertical
                ? y >= bounds.Top && y < bounds.Bottom && x >= bounds.Left - 8 * scale && x < bounds.Right + 6 * scale
                : x >= bounds.Left && x < bounds.Right && y >= bounds.Top - 7 * scale && y < bounds.Bottom + 7 * scale)
            {
                var key = DisplayedKey(frame, button, turns);
                // The renderer adds the independent window's manual rotation
                // to the device orientation. Only the latter affects iPadOS.
                var deviceKey = frame.Id.StartsWith("ipad", StringComparison.Ordinal)
                    ? RotateVolumeKey(key, button.Edge, turns - windowTurns) : key;
                return new(key, edge, bounds) { DeviceKey = deviceKey };
            }
        }
        return null;
    }

    // In portrait, + is the upper side key or the rightmost top key.
    // Resolve after rotation so the hint and the captured click agree.
    private static FrameKey DisplayedKey(DeviceFrameProfile frame, FrameButton button, int turns)
    {
        return frame.Id.StartsWith("ipad", StringComparison.Ordinal) ||
            frame.Id.StartsWith("iphone-duo", StringComparison.Ordinal)
            ? RotateVolumeKey(button.Key, button.Edge, turns) : button.Key;
    }

    private static FrameKey RotateVolumeKey(FrameKey key, FrameEdge portraitEdge, int turns)
    {
        if (key is not (FrameKey.VolumeUp or FrameKey.VolumeDown)) return key;
        var swap = (turns & 3) switch
        {
            1 => portraitEdge == FrameEdge.Top,
            2 => true,
            3 => portraitEdge != FrameEdge.Top,
            _ => false,
        };
        if (!swap) return key;
        return key == FrameKey.VolumeUp ? FrameKey.VolumeDown : FrameKey.VolumeUp;
    }
}
