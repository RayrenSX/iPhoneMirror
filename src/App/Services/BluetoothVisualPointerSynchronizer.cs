using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

internal readonly record struct BluetoothPointerObservation(
    double X, double Y, double Confidence);

/// <summary>
/// Finds the iOS AssistiveTouch pointer from motion between mirrored frames.
/// A commanded HID move produces an old-pointer and a new-pointer region; the
/// command direction distinguishes the new region from the old one.
/// </summary>
internal sealed class BluetoothPointerMotionDetector
{
    private const int DifferenceThreshold = 54;
    private const int MinimumArea = 10;
    private const int MaximumArea = 6000;

    internal BluetoothPointerObservation? Detect(VideoFrame before,
        VideoFrame after, (double X, double Y)? previous,
        (int X, int Y) command)
    {
        if (before.Width != after.Width || before.Height != after.Height ||
            before.Stride != after.Stride || before.Width < 16 || before.Height < 16 ||
            before.Pixels.Length < checked((int)(before.Stride * before.Height)) ||
            after.Pixels.Length < checked((int)(after.Stride * after.Height)))
            return null;

        var width = checked((int)after.Width);
        var height = checked((int)after.Height);
        var changed = new bool[checked(width * height)];
        for (var y = 1; y < height - 1; ++y)
        {
            var beforeRow = checked((int)(y * before.Stride));
            var afterRow = checked((int)(y * after.Stride));
            for (var x = 1; x < width - 1; ++x)
            {
                var offset = afterRow + x * 4;
                var oldOffset = beforeRow + x * 4;
                var difference = Math.Abs(after.Pixels[offset] - before.Pixels[oldOffset]) +
                    Math.Abs(after.Pixels[offset + 1] - before.Pixels[oldOffset + 1]) +
                    Math.Abs(after.Pixels[offset + 2] - before.Pixels[oldOffset + 2]);
                changed[y * width + x] = difference >= DifferenceThreshold;
            }
        }

        var commandLength = Math.Sqrt((double)command.X * command.X +
            (double)command.Y * command.Y);
        if (commandLength < 1) return null;
        var ux = command.X / commandLength;
        var uy = command.Y / commandLength;

        var components = FindComponents(changed, width, height);
        if (previous is { } near && Math.Abs(command.X) <= 12 &&
            Math.Abs(command.Y) <= 12)
        {
            var visible = DetectVisibleNear(before, after, near, command);
            if (visible is not null) return visible;
        }
        if (previous is { } overlayNear && Math.Abs(command.X) <= 16 &&
            Math.Abs(command.Y) <= 16)
        {
            var overlay = DetectOverlayMotion(before, after, overlayNear, command);
            if (overlay is not null) return overlay;
        }

        if (previous is { } known)
        {
            // On a busy or animated page the pointer's two difference regions
            // are often split into fragments or joined to changing content.
            // Look for two compact change concentrations anchored at the last
            // measured position and in the commanded direction. This does not
            // require the backgrounds under the old and new pointer to match.
            var guided = DetectGuidedChange(changed, width, height, known,
                command);
            if (guided is not null) return guided;

            var tracked = TrackTemplate(before, after, known, (ux, uy), command, changed);
            if (tracked is not null) return tracked;
        }

        if (components.Count == 0) return null;

        // iOS may hide its pointer while idle. The first HID move then draws
        // just one new circular cursor, with no old-pointer region to pair.
        var single = components.Where(IsPointerShape)
            .ToList();
        if (single.Count == 1 && (components.Count == 1 || previous is not null))
            return new(single[0].X, single[0].Y,
                previous is null ? 0.7 : 0.5);

        // Acquisition uses a small diagonal probe. The cursor creates two
        // similarly-sized regions; the region farther in the probe direction
        // is the new pointer location.
        (Component Old, Component New, double Score)? pair = null;
        for (var i = 0; i < components.Count; ++i)
        for (var j = 0; j < components.Count; ++j)
        {
            if (i == j) continue;
            var old = components[i];
            var candidate = components[j];
            if (!IsPointerShape(old) || !IsPointerShape(candidate)) continue;
            var dx = candidate.X - old.X;
            var dy = candidate.Y - old.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance is < 1 or > 160) continue;
            var alignment = (dx * ux + dy * uy) / distance;
            if (alignment < 0.55) continue;
            var areaRatio = (double)Math.Min(old.Area, candidate.Area) /
                Math.Max(old.Area, candidate.Area);
            if (areaRatio < 0.35) continue;
            var score = alignment * 3 + areaRatio - distance / 320.0;
            if (pair is null || score > pair.Value.Score)
                pair = (old, candidate, score);
        }
        return pair is { } found
            ? new(found.New.X, found.New.Y,
                Math.Clamp((found.Score - 1) / 3, 0, 1))
            : null;
    }

    private static BluetoothPointerObservation? DetectGuidedChange(
        bool[] changed, int width, int height, (double X, double Y) previous,
        (int X, int Y) command)
    {
        var commandLength = Math.Sqrt((double)command.X * command.X +
            (double)command.Y * command.Y);
        // The small-move overlay detector is more precise when the old and new
        // discs overlap. This path is for the larger corrections which are
        // most likely to disappear into a complex page.
        if (commandLength < 24) return null;

        var integral = new int[(width + 1) * (height + 1)];
        for (var y = 0; y < height; ++y)
        {
            var rowTotal = 0;
            for (var x = 0; x < width; ++x)
            {
                if (changed[y * width + x]) ++rowTotal;
                integral[(y + 1) * (width + 1) + x + 1] =
                    integral[y * (width + 1) + x + 1] + rowTotal;
            }
        }

        (int Count, int Area) Box(int centerX, int centerY, int radius)
        {
            var left = Math.Max(0, centerX - radius);
            var top = Math.Max(0, centerY - radius);
            var right = Math.Min(width - 1, centerX + radius);
            var bottom = Math.Min(height - 1, centerY + radius);
            if (left > right || top > bottom) return (0, 0);
            var stride = width + 1;
            var count = integral[(bottom + 1) * stride + right + 1] -
                integral[top * stride + right + 1] -
                integral[(bottom + 1) * stride + left] +
                integral[top * stride + left];
            return (count, (right - left + 1) * (bottom - top + 1));
        }

        static double Density((int Count, int Area) box) =>
            box.Area == 0 ? 0 : (double)box.Count / box.Area;

        var oldX = Math.Clamp((int)Math.Round(previous.X), 0, width - 1);
        var oldY = Math.Clamp((int)Math.Round(previous.Y), 0, height - 1);
        var oldInner = Box(oldX, oldY, 7);
        var oldOuter = Box(oldX, oldY, 13);
        var oldInnerDensity = Density(oldInner);
        var oldRingArea = oldOuter.Area - oldInner.Area;
        var oldRingDensity = oldRingArea <= 0 ? 0 :
            (double)(oldOuter.Count - oldInner.Count) / oldRingArea;
        var oldContrast = oldInnerDensity - oldRingDensity;
        if (oldInner.Count < 8 ||
            oldContrast < 0.025 && oldInnerDensity < 0.24)
            return null;

        static int AxisLimit(int value) => Math.Abs(value) < 3 ? 2 :
            Math.Min(112, (int)Math.Ceiling(Math.Abs(value) * 2.5 + 8));
        var limitX = AxisLimit(command.X);
        var limitY = AxisLimit(command.Y);
        var ux = command.X / commandLength;
        var uy = command.Y / commandLength;
        var bestScore = double.NegativeInfinity;
        var bestX = 0;
        var bestY = 0;
        for (var dy = -limitY; dy <= limitY; dy += 2)
        for (var dx = -limitX; dx <= limitX; dx += 2)
        {
            var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
            // Do not score the far edge of the disappearing old disc as a
            // new pointer. Overlapping moves are handled by the dedicated
            // small-motion detectors above.
            if (distance < 14 || distance > 112) continue;
            var progress = dx * ux + dy * uy;
            var alignment = progress / distance;
            var crossTrack = Math.Abs(dx * uy - dy * ux);
            var candidateX = oldX + dx;
            var candidateY = oldY + dy;
            var candidateTouchesEdge = candidateX <= 7 || candidateY <= 7 ||
                candidateX >= width - 8 || candidateY >= height - 8;
            if (progress < 4 ||
                alignment < (candidateTouchesEdge ? 0.55 : 0.86) ||
                crossTrack > Math.Max(10, commandLength * 0.32) &&
                    !candidateTouchesEdge ||
                Math.Abs(command.X) >= 5 && dx * Math.Sign(command.X) < -2 ||
                Math.Abs(command.Y) >= 5 && dy * Math.Sign(command.Y) < -2)
                continue;

            if (candidateX < 0 || candidateX >= width ||
                candidateY < 0 || candidateY >= height) continue;
            var inner = Box(candidateX, candidateY, 7);
            if (inner.Count < 8) continue;
            var outer = Box(candidateX, candidateY, 13);
            var innerDensity = Density(inner);
            var ringArea = outer.Area - inner.Area;
            var ringDensity = ringArea <= 0 ? 0 :
                (double)(outer.Count - inner.Count) / ringArea;
            var contrast = innerDensity - ringDensity;
            if (contrast < 0.025 && innerDensity < 0.24) continue;

            // Prefer a compact, directionally consistent pair. A mild
            // distance prior breaks ties but permits nonlinear HID response
            // and clipping at the screen edge.
            var densityBalance = Math.Min(oldInnerDensity, innerDensity);
            var expectedDistance = commandLength * 0.65;
            var distancePenalty = Math.Abs(distance - expectedDistance) /
                (commandLength + 8);
            var score = densityBalance * 3 + oldContrast + contrast * 2 +
                alignment * 0.8 - distancePenalty * 0.25;
            if (score <= bestScore) continue;
            bestScore = score;
            bestX = candidateX;
            bestY = candidateY;
        }
        if (!double.IsFinite(bestScore)) return null;

        // This observation is intentionally tentative. ObserveMoveAsync must
        // find the same location in a second AirPlay frame before the
        // controller accepts it, which rejects one-frame page animation.
        return new(bestX, bestY, 0.6);
    }

    // A fast mouse can travel hundreds of pixels on the normal acquisition
    // report. Measure two separate discs on a short move before assuming a
    // high gain. Never infer it from a single moving icon or a clipped disc.
    internal readonly record struct Probe(double X, double Y, double Radius, double Gain,
        double OldX, double OldY, bool Perpendicular);

    internal static Probe? MeasureFastMove(VideoFrame before, VideoFrame after,
        int dx, int dy, bool detectRotation = false)
    {
        if (!Comparable(before, after) || dx == 0 || dy == 0) return null;
        int width = (int)after.Width, height = (int)after.Height;
        var mask = new bool[width * height];
        int changes = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (!Changed(before, after, x, y)) continue;
            mask[y * width + x] = true;
            if (++changes > 5000) return null;
        }
        var discs = FindComponents(mask, width, height).Where(c =>
            c.Width is >= 8 and <= 34 && Math.Abs(c.Width - c.Height) <= 3 &&
            c.Area >= .54 * c.Width * c.Height && c.Area <= .91 * c.Width * c.Height &&
            c.X > c.Width / 2 && c.Y > c.Height / 2 &&
            c.X < width - c.Width / 2 - 1 && c.Y < height - c.Height / 2 - 1).ToArray();
        Probe? match = null;
        for (int axis = 0; axis <= (detectRotation ? 1 : 0); axis++)
        foreach (var a in discs)
        foreach (var b in discs)
        {
            var gx = (b.X - a.X) / (axis == 0 ? dx : dy);
            var gy = (b.Y - a.Y) / (axis == 0 ? dy : -dx);
            if (gx is < 3.1 or > 16 || gy is < 3.1 or > 16 ||
                Math.Abs(gx - gy) > Math.Max(gx, gy) * .24 ||
                Math.Abs(a.Width - b.Width) > 3 || Math.Abs(a.Height - b.Height) > 3 ||
                Math.Min(a.Area, b.Area) < .6 * Math.Max(a.Area, b.Area)) continue;
            if (match != null) return null;
            match = new(b.X, b.Y, (a.Width + a.Height + b.Width + b.Height) / 8d,
                (gx + gy) * .5, a.X, a.Y, axis != 0);
        }
        return match;
    }

    private static bool Comparable(VideoFrame before, VideoFrame after) =>
        before.Width == after.Width && before.Height == after.Height &&
        before.Stride == after.Stride && before.Stride >= (long)before.Width * 4 &&
        before.Pixels.Length >= (long)before.Stride * before.Height &&
        after.Pixels.Length >= (long)after.Stride * after.Height &&
        after.Timestamp100Ns > before.Timestamp100Ns;

    private static bool Changed(VideoFrame before, VideoFrame after, int x, int y)
    {
        int i = y * (int)before.Stride + x * 4;
        return Math.Abs(before.Pixels[i] - after.Pixels[i]) +
            Math.Abs(before.Pixels[i + 1] - after.Pixels[i + 1]) +
            Math.Abs(before.Pixels[i + 2] - after.Pixels[i + 2]) >= DifferenceThreshold;
    }

    // Compare the two changed crescents when the pointer discs overlap.
    // Search along the commanded direction only. UI changes outside the
    // expected path do not participate in the fit.
    internal static BluetoothPointerObservation? TrackFastMove(VideoFrame before, VideoFrame after,
        (double X, double Y) prior, (int X, int Y) command, double radius, double gain)
    {
        if (!Comparable(before, after)) return null;
        var length = Math.Sqrt(command.X * command.X + command.Y * command.Y);
        if (length == 0) return null;
        int w = (int)after.Width, h = (int)after.Height;
        int ox = (int)Math.Round(prior.X), oy = (int)Math.Round(prior.Y);
        int r = (int)Math.Round(radius);
        double ux = command.X / length, uy = command.Y / length;
        double best = 0;
        int bx = 0, by = 0;
        int minimum = Math.Max(2, (int)(length * Math.Min(gain, 10) * .48));
        int maximum = (int)Math.Ceiling(length * Math.Max(gain * 1.65,
            length >= 16 && gain >= 6 ? 16 : 0) + 2);
        // Distant moves produce two disjoint discs. Reject empty positions
        // along the ray before fitting the full template. Keep the exact
        // crescent fit for overlapping discs and the same acceptance criteria.
        bool HasMotion(int cx, int cy)
        {
            int hits = 0;
            int step = Math.Max(1, r / 3);
            for (int dy = -2; dy <= 2; ++dy)
            for (int dx = -2; dx <= 2; ++dx)
            {
                int x = cx + step * dx, y = cy + step * dy;
                if ((uint)x < w && (uint)y < h && Changed(before, after, x, y) && ++hits >= 4)
                    return true;
            }
            return false;
        }
        if (minimum > 2 * r + 3 && !HasMotion(ox, oy)) return null;
        // Long reports can drift sideways by several pixels as iOS
        // accelerates the axes. Coarse search first, then refine locally.
        int stepSize = minimum > 2 * r + 3 && r >= 7 ? 3 : 1;
        for (int distance = minimum; distance <= maximum; distance += stepSize)
        {
            int limit = stepSize == 1 ? 2 : Math.Clamp(distance / 18, 3, 18);
            for (int offset = -limit; offset <= limit; offset += stepSize)
            {
                int nx = (int)Math.Round(prior.X + ux * distance - uy * offset);
                int ny = (int)Math.Round(prior.Y + uy * distance + ux * offset);
                Score(nx, ny, distance > 2 * r + 3);
            }
        }
        if (stepSize > 1 && best > 0)
        {
            int cx = bx, cy = by;
            for (int y = cy - 3; y <= cy + 3; ++y)
            for (int x = cx - 3; x <= cx + 3; ++x)
                Score(x, y, false);
        }

        void Score(int nx, int ny, bool screenMotion)
        {
            if (nx < 0 || nx >= w || ny < 0 || ny >= h) return;
            if (screenMotion && !HasMotion(nx, ny)) return;
            int oldHits = 0, newHits = 0, oldArea = 0, newArea = 0, extra = 0;
            for (int k = 0; k < 2; ++k)
            {
                int cx = k == 0 ? ox : nx, cy = k == 0 ? oy : ny;
                for (int y = Math.Max(0, cy-r-2); y <= Math.Min(h-1, cy+r+2); y++)
                for (int x = Math.Max(0, cx-r-2); x <= Math.Min(w-1, cx+r+2); x++)
                {
                    int a = (x-ox)*(x-ox) + (y-oy)*(y-oy);
                    int b = (x-nx)*(x-nx) + (y-ny)*(y-ny);
                    if ((k == 0 && b < a) || (k == 1 && a <= b)) continue;
                    bool changed = Changed(before, after, x, y);
                    if ((a <= radius*radius) == (b <= radius*radius))
                    {
                        if (changed) extra++;
                        continue;
                    }
                    if (k == 0) { oldArea++; if (changed) oldHits++; }
                    else { newArea++; if (changed) newHits++; }
                }
            }
            if (oldHits < 10 || newHits < 10 || oldHits < oldArea * .52 || newHits < newArea * .52) return;
            var score = (oldHits + newHits) / (double)(oldArea + newArea + extra);
            if (score > best) { best = score; bx = nx; by = ny; }
        }
        if (best < .52) return null;
        // Recover the new disc from the two crescents. Keep the fractional
        // centre so rounding cannot turn a near miss into a confirmed tap.
        int count = 0, sumX = 0, sumY = 0;
        for (int y = Math.Max(0, by - r - 2); y <= Math.Min(h - 1, by + r + 2); y++)
        for (int x = Math.Max(0, bx - r - 2); x <= Math.Min(w - 1, bx + r + 2); x++)
        {
            if ((x - bx) * (x - bx) + (y - by) * (y - by) > (radius + 1.5) * (radius + 1.5)) continue;
            bool wasInside = (x - prior.X) * (x - prior.X) + (y - prior.Y) * (y - prior.Y) <= radius * radius;
            if (wasInside == Changed(before, after, x, y)) continue;
            count++;
            sumX += x;
            sumY += y;
        }
        if (count > 0 && Math.Abs((double)sumX / count - bx) <= 1 && Math.Abs((double)sumY / count - by) <= 1)
            return new((double)sumX / count, (double)sumY / count, best);
        return new(bx, by, best);
    }

    private static bool IsPointerShape(Component component)
    {
        var width = component.Width;
        var height = component.Height;
        var fill = (double)component.Area / (width * height);
        return width is >= 6 and <= 24 && height is >= 6 and <= 24 &&
            (double)Math.Min(width, height) / Math.Max(width, height) >= 0.7 &&
            fill is >= 0.45 and <= 0.95;
    }

    // A one-pixel move can be too small to form two changed components. Read
    // the actual circular cursor in the new frame near its last known place.
    private static BluetoothPointerObservation? DetectVisibleNear(VideoFrame before,
        VideoFrame frame, (double X, double Y) previous,
        (int X, int Y) command)
    {
        var width = (int)frame.Width;
        var height = (int)frame.Height;
        var referenceX = Math.Clamp((int)Math.Round(previous.X), 0, width - 1);
        var referenceY = Math.Clamp((int)Math.Round(previous.Y), 0, height - 1);
        var referenceOffset = referenceY * (int)before.Stride + referenceX * 4;
        var referenceB = before.Pixels[referenceOffset];
        var referenceG = before.Pixels[referenceOffset + 1];
        var referenceR = before.Pixels[referenceOffset + 2];
        var minX = Math.Max(0, (int)Math.Round(previous.X) - 20);
        var maxX = Math.Min(width - 1, (int)Math.Round(previous.X) + 20);
        var minY = Math.Max(0, (int)Math.Round(previous.Y) - 20);
        var maxY = Math.Min(height - 1, (int)Math.Round(previous.Y) + 20);
        var mask = new bool[width * height];
        for (var y = minY; y <= maxY; ++y)
        for (var x = minX; x <= maxX; ++x)
        {
            var offset = y * (int)frame.Stride + x * 4;
            var b = frame.Pixels[offset];
            var g = frame.Pixels[offset + 1];
            var r = frame.Pixels[offset + 2];
            // The AssistiveTouch disc is translucent: over an orange button
            // its center is orange, not gray. Use the last observed cursor's
            // color for a small local move, then verify actual frame change.
            mask[y * width + x] =
                Math.Abs(b - referenceB) <= 24 &&
                Math.Abs(g - referenceG) <= 24 &&
                Math.Abs(r - referenceR) <= 24;
        }
        var candidate = FindComponents(mask, width, height)
            .Where(IsPointerShape)
            .Where(component =>
            {
                // A calculator button or other gray circular UI element can
                // sit beside the pointer. Its center remains stationary even
                // when the real pointer moves away from it.
                var progress = ((component.X - previous.X) * command.X +
                    (component.Y - previous.Y) * command.Y) /
                    Math.Sqrt((double)command.X * command.X +
                        (double)command.Y * command.Y);
                return progress >= 0.5 &&
                    HasLocalVisualChange(before, frame, component.X,
                        component.Y);
            })
            .OrderBy(component => Math.Pow(component.X - previous.X, 2) +
                Math.Pow(component.Y - previous.Y, 2))
            .FirstOrDefault();
        if (candidate.Area == 0 ||
            Math.Abs(candidate.X - previous.X) > 12 ||
            Math.Abs(candidate.Y - previous.Y) > 12) return null;
        // Local color matching is deliberately tentative. On a busy page a
        // nearby icon can have the same color and shape, so require a second
        // frame before this position becomes controller state.
        return new(candidate.X, candidate.Y, 0.65);
    }

    private static bool HasLocalVisualChange(VideoFrame before, VideoFrame after,
        double centerX, double centerY)
    {
        var center = (X: (int)Math.Round(centerX), Y: (int)Math.Round(centerY));
        var changed = 0;
        for (var y = Math.Max(0, center.Y - 6);
             y <= Math.Min((int)after.Height - 1, center.Y + 6); ++y)
        for (var x = Math.Max(0, center.X - 6);
             x <= Math.Min((int)after.Width - 1, center.X + 6); ++x)
        {
            var offset = y * (int)after.Stride + x * 4;
            var difference = Math.Abs(after.Pixels[offset] - before.Pixels[offset]) +
                Math.Abs(after.Pixels[offset + 1] - before.Pixels[offset + 1]) +
                Math.Abs(after.Pixels[offset + 2] - before.Pixels[offset + 2]);
            if (difference >= 12 && ++changed >= 2) return true;
        }
        return false;
    }

    // A translucent disc changes color with the pixels underneath it. Match
    // its disappearance at the old location with its appearance nearby,
    // instead of requiring the new disc to retain the old RGB value.
    private static BluetoothPointerObservation? DetectOverlayMotion(
        VideoFrame before, VideoFrame after, (double X, double Y) previous,
        (int X, int Y) command)
    {
        var oldX = (int)Math.Round(previous.X);
        var oldY = (int)Math.Round(previous.Y);
        var width = (int)after.Width;
        var height = (int)after.Height;
        var stride = (int)after.Stride;
        var bestScore = 0.0;
        var bestX = 0;
        var bestY = 0;
        var commandLength = Math.Sqrt((double)command.X * command.X +
            (double)command.Y * command.Y);
        int[] radii = [5, 9, 12];
        for (var dy = -12; dy <= 12; ++dy)
        for (var dx = -12; dx <= 12; ++dx)
        {
            var progress = (dx * command.X + dy * command.Y) / commandLength;
            if (progress < 0.5 || Math.Abs(dx) > Math.Abs(command.X) + 4 ||
                Math.Abs(dy) > Math.Abs(command.Y) + 4 ||
                Math.Abs(command.X) < 3 && Math.Abs(dx) > 2 ||
                Math.Abs(command.Y) < 3 && Math.Abs(dy) > 2) continue;
            var centerX = oldX + dx;
            var centerY = oldY + dy;
            if (centerX < 0 || centerX >= width ||
                centerY < 0 || centerY >= height) continue;
            foreach (var radius in radii)
            {
                long oldRemoval = 0;
                long newAppearance = 0;
                for (var py = Math.Max(0, Math.Min(oldY, centerY) - radius);
                     py <= Math.Min(height - 1, Math.Max(oldY, centerY) + radius);
                     ++py)
                for (var px = Math.Max(0, Math.Min(oldX, centerX) - radius);
                     px <= Math.Min(width - 1, Math.Max(oldX, centerX) + radius);
                     ++px)
                {
                    var inOld = (px - oldX) * (px - oldX) +
                        (py - oldY) * (py - oldY) <= radius * radius;
                    var inNew = (px - centerX) * (px - centerX) +
                        (py - centerY) * (py - centerY) <= radius * radius;
                    if (inOld == inNew) continue;
                    var offset = py * stride + px * 4;
                    var delta = after.Pixels[offset] - before.Pixels[offset] +
                        after.Pixels[offset + 1] - before.Pixels[offset + 1] +
                        after.Pixels[offset + 2] - before.Pixels[offset + 2];
                    if (inOld) oldRemoval += delta;
                    else newAppearance += delta;
                }
                if (oldRemoval * newAppearance >= 0) continue;
                var score = Math.Min(Math.Abs(oldRemoval),
                    Math.Abs(newAppearance));
                if (score < 300 || score <= bestScore) continue;
                bestScore = score;
                bestX = centerX;
                bestY = centerY;
            }
        }
        return bestScore > 0 ? new(bestX, bestY, 0.65) : null;
    }

    private static BluetoothPointerObservation? TrackTemplate(VideoFrame before,
        VideoFrame after, (double X, double Y) previous,
        (double X, double Y) direction, (int X, int Y) command,
        bool[] changed)
    {
        var oldX = (int)Math.Round(previous.X);
        var oldY = (int)Math.Round(previous.Y);
        var width = (int)before.Width;
        var height = (int)before.Height;
        // Keep a usable patch when the phone cursor is close to an edge.
        var radius = Math.Min(12, Math.Min(Math.Min(oldX, oldY),
            Math.Min(width - 1 - oldX, height - 1 - oldY)));
        if (radius < 3) return null;

        long Score(int dx, int dy)
        {
            var candidateX = oldX + dx;
            var candidateY = oldY + dy;
            if (candidateX < 0 || candidateY < 0 ||
                candidateX >= width || candidateY >= height)
                return long.MaxValue;
            long error = 0;
            var samples = 0;
            for (var py = -radius; py <= radius; py += 2)
            for (var px = -radius; px <= radius; px += 2)
            {
                if (candidateX + px < 0 || candidateX + px >= width ||
                    candidateY + py < 0 || candidateY + py >= height) continue;
                var oldOffset = (oldY + py) * (int)before.Stride +
                    (oldX + px) * 4;
                var newOffset = (candidateY + py) * (int)after.Stride +
                    (candidateX + px) * 4;
                error += Math.Abs(before.Pixels[oldOffset] - after.Pixels[newOffset]) +
                    Math.Abs(before.Pixels[oldOffset + 1] - after.Pixels[newOffset + 1]) +
                    Math.Abs(before.Pixels[oldOffset + 2] - after.Pixels[newOffset + 2]);
                ++samples;
            }
            return samples < 12 ? long.MaxValue : error * 100 / samples;
        }

        var stationaryError = Score(0, 0);
        if (stationaryError < 1000) return null;
        bool Allowed(int dx, int dy, double distance)
        {
            if (distance is < 1 or > 112 ||
                dx * direction.X + dy * direction.Y < distance * 0.25 ||
                Math.Abs(command.X) >= 5 && dx * Math.Sign(command.X) < -2 ||
                Math.Abs(command.Y) >= 5 && dy * Math.Sign(command.Y) < -2)
                return false;
            var centerX = oldX + dx;
            var centerY = oldY + dy;
            for (var py = -6; py <= 6; ++py)
            for (var px = -6; px <= 6; ++px)
            {
                var x = centerX + px;
                var y = centerY + py;
                if (x >= 0 && x < width && y >= 0 && y < height &&
                    changed[y * width + x]) return true;
            }
            return false;
        }
        var bestScore = stationaryError;
        var bestX = 0;
        var bestY = 0;
        for (var dy = -96; dy <= 96; dy += 3)
        for (var dx = -96; dx <= 96; dx += 3)
        {
            var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
            if (distance < 3 || !Allowed(dx, dy, distance)) continue;
            var score = Score(dx, dy);
            if (score >= bestScore) continue;
            bestScore = score;
            bestX = dx;
            bestY = dy;
        }
        for (var dy = bestY - 3; dy <= bestY + 3; ++dy)
        for (var dx = bestX - 3; dx <= bestX + 3; ++dx)
        {
            var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
            if (!Allowed(dx, dy, distance)) continue;
            var score = Score(dx, dy);
            if (score >= bestScore) continue;
            bestScore = score;
            bestX = dx;
            bestY = dy;
        }
        if (bestX == 0 && bestY == 0 || bestScore > stationaryError * 0.85)
            return null;
        return new(previous.X + bestX, previous.Y + bestY,
            Math.Clamp(1.0 - (double)bestScore / stationaryError, 0, 1));
    }

    private static List<Component> FindComponents(bool[] changed, int width,
        int height)
    {
        var visited = new bool[changed.Length];
        var queue = new int[changed.Length];
        var result = new List<Component>();
        for (var index = 0; index < changed.Length; ++index)
        {
            if (!changed[index] || visited[index]) continue;
            var head = 0;
            var tail = 0;
            queue[tail++] = index;
            visited[index] = true;
            var area = 0;
            long sumX = 0, sumY = 0;
            var minX = width;
            var minY = height;
            var maxX = 0;
            var maxY = 0;
            while (head < tail)
            {
                var current = queue[head++];
                var x = current % width;
                var y = current / width;
                ++area;
                sumX += x;
                sumY += y;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                for (var oy = -1; oy <= 1; ++oy)
                for (var ox = -1; ox <= 1; ++ox)
                {
                    if (ox == 0 && oy == 0) continue;
                    var nx = x + ox;
                    var ny = y + oy;
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                    var neighbor = ny * width + nx;
                    if (!changed[neighbor] || visited[neighbor]) continue;
                    visited[neighbor] = true;
                    queue[tail++] = neighbor;
                }
            }
            var componentWidth = maxX - minX + 1;
            var componentHeight = maxY - minY + 1;
            if (area < MinimumArea || area > MaximumArea ||
                componentWidth > 160 || componentHeight > 160) continue;
            result.Add(new((double)sumX / area, (double)sumY / area, area,
                componentWidth, componentHeight));
        }
        return result;
    }

    private readonly record struct Component(double X, double Y, int Area,
        int Width, int Height);
}

/// <summary>
/// Closed-loop pointer controller. Windows supplies the target position while
/// mirrored video supplies the measured iOS pointer position. Every correction
/// is verified from a newer frame and updates the per-axis HID gain.
/// </summary>
internal sealed class BluetoothVisualPointerSynchronizer : IAsyncDisposable
{
    private const int ProbeX = 64;
    private const int ProbeY = 40;
    private const int RecoveryProbeX = 32;
    private const int RecoveryProbeY = 24;
    private const int MaximumCorrection = 96;
    private const int ReportStep = 16;
    private const double PositionTolerancePixels = 3.5;
    private const double SwipeCompletionTolerancePixels = 14;
    private const int PostSwipeSettleMilliseconds = 220;
    private const int PostSystemSwipeSettleMilliseconds = 450;
    private readonly Func<VideoFrame?> _capture;
    private readonly Func<IReadOnlyList<BluetoothFollowReport>, CancellationToken, Task<bool>> _send;
    private readonly Action<string> _log;
    private readonly Func<int, int, (int X, int Y)> _mapCommand;
    private readonly BluetoothPointerMotionDetector _detector = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _gate = new();
    private Task? _loop;
    private (double X, double Y) _target;
    private bool _buttonDown;
    private bool _sentPressed;
    private int _pendingTaps;
    private long _tapDeadline;
    private long _settledVersion = -1;
    private (double X, double Y) _pressTarget;
    private (int X, int Y)? _pressScreenPosition;
    private readonly Queue<SwipeRequest> _pendingSwipes = new();
    private bool _hasTarget;
    private long _targetVersion;
    private (int X, int Y)? _lastScreenPosition;
    private (double X, double Y)? _actual;
    private (double X, double Y)? _lastKnown;
    private int _correctionTurns;
    private double _fastRadius;
    private double _fastGain;
    private bool _calibrated;
    private double _gainX = 1.0;
    private double _gainY = 1.0;
    private int _gainSamplesX;
    private int _gainSamplesY;

    private readonly record struct SwipeRequest(
        (double X, double Y) Start, (double X, double Y) End,
        bool IsBottomSystemGesture);

    private const double SwipeDistanceScale = 0.75;

    internal static (double X, double Y) ShortenedSwipeEnd(
        (double X, double Y) start, (double X, double Y) end) =>
        (start.X + (end.X - start.X) * SwipeDistanceScale,
         start.Y + (end.Y - start.Y) * SwipeDistanceScale);

    internal static bool IsBottomSystemGesture(
        (double X, double Y) start, (double X, double Y) end)
    {
        var upward = start.Y - end.Y;
        return start.Y >= 0.88 && upward >= 0.03 &&
            upward >= Math.Abs(end.X - start.X) * 1.25;
    }

    internal static (double X, double Y) SelectSwipeEnd(
        (double X, double Y) start, (double X, double Y) end) =>
        IsBottomSystemGesture(start, end)
            // The home gesture needs the full upward travel. Ignore small
            // horizontal hand jitter so iOS sees a clean edge gesture.
            ? (start.X, end.Y)
            : ShortenedSwipeEnd(start, end);

    internal BluetoothVisualPointerSynchronizer(Func<VideoFrame?> capture,
        Func<IReadOnlyList<BluetoothFollowReport>, CancellationToken, Task<bool>> send,
        Func<int, int, (int X, int Y)> mapCommand, Action<string> log)
    {
        _capture = capture;
        _send = send;
        _mapCommand = mapCommand;
        _log = log;
    }

    internal void UpdateTarget(double x, double y, bool? pressed,
        (int X, int Y)? screenPosition = null)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || x > 1 ||
            y < 0 || y > 1) return;
        lock (_gate)
        {
            if (pressed == true && !_buttonDown)
            {
                _buttonDown = true;
                _pressTarget = (x, y);
                _pressScreenPosition = screenPosition;
            }
            else if (pressed == false && _buttonDown)
            {
                _buttonDown = false;
                if (IsSwipe(_pressTarget, (x, y),
                        _pressScreenPosition, screenPosition))
                {
                    var end = (X: x, Y: y);
                    var isBottomSystemGesture = IsBottomSystemGesture(
                        _pressTarget, end);
                    _pendingSwipes.Enqueue(new(_pressTarget,
                        SelectSwipeEnd(_pressTarget, end),
                        isBottomSystemGesture));
                }
                else
                {
                    ++_pendingTaps;
                    _tapDeadline = Environment.TickCount64 + 2300;
                }
            }
            var nextTarget = _buttonDown ? _pressTarget : (x, y);
            // A pending click belongs only to the point where it was released.
            if (pressed != false && nextTarget != _target) _pendingTaps = 0;
            if (!_hasTarget || (screenPosition is { } physical
                ? _lastScreenPosition != physical
                : _target != nextTarget)) ++_targetVersion;
            _lastScreenPosition = screenPosition;
            _target = nextTarget;
            _hasTarget = true;
            if (_loop is null || _loop.IsCompleted)
            {
                _actual = null;
                _loop = Task.Run(RunAsync);
            }
        }
    }

    private static bool IsSwipe((double X, double Y) start,
        (double X, double Y) end, (int X, int Y)? startScreen,
        (int X, int Y)? endScreen)
    {
        if (startScreen is { } a && endScreen is { } b)
            return Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) >= 64;
        return Math.Pow(start.X - end.X, 2) +
            Math.Pow(start.Y - end.Y, 2) >= 0.025 * 0.025;
    }

    private void CancelUnlocatedTaps()
    {
        lock (_gate)
        {
            if (_pendingTaps == 0) return;
            _pendingTaps = 0;
        }
        _log("follow_visual_tap_cancelled");
    }

    private async Task RunAsync()
    {
        var cancellation = _cancellation.Token;
        var consecutiveFailures = 0;
        var consecutiveNoMotion = 0;
        var stableObservations = 0;
        long fineTargetVersion = -1;
        int fineCorrections = 0;
        long lastStableObservationTick = 0;
        long lastProbeVersion = -1;
        long lastAutomaticRecoveryVersion = -1;
        long scheduledAutomaticRecoveryVersion = -1;
        var reverseInitialRetry = false;
        SwipeRequest? activeSwipe = null;
        var swipeHeld = false;
        long swipeDeadline = 0;
        long postSwipeResumeTick = 0;
        async Task<bool> ReleaseSwipeAsync()
        {
            if (!swipeHeld) return true;
            var settleMilliseconds = activeSwipe is
                { IsBottomSystemGesture: true }
                ? PostSystemSwipeSettleMilliseconds
                : PostSwipeSettleMilliseconds;
            if (!await _send([new(0, 0, 0)], cancellation)
                    .ConfigureAwait(false)) return false;
            _sentPressed = false;
            swipeHeld = false;
            activeSwipe = null;
            postSwipeResumeTick = Environment.TickCount64 +
                settleMilliseconds;
            return true;
        }
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (swipeHeld && Environment.TickCount64 >= swipeDeadline)
                {
                    if (!await ReleaseSwipeAsync().ConfigureAwait(false)) break;
                    _actual = null;
                    _log("follow_visual_swipe_cancelled reason=timeout");
                }
                if (!swipeHeld && Environment.TickCount64 < postSwipeResumeTick)
                {
                    await Task.Delay(16, cancellation).ConfigureAwait(false);
                    continue;
                }
                (double X, double Y) target;
                bool pendingTap;
                long targetVersion;
                lock (_gate)
                {
                    if (!_hasTarget) break;
                    if (activeSwipe is null && _pendingSwipes.Count > 0)
                        activeSwipe = _pendingSwipes.Dequeue();
                    target = activeSwipe is { } swipe
                        ? swipeHeld ? swipe.End : swipe.Start
                        : _target;
                    if (_pendingTaps > 0 && Environment.TickCount64 >= _tapDeadline)
                    {
                        _pendingTaps = 0;
                        _log("follow_visual_tap_cancelled");
                    }
                    pendingTap = activeSwipe is null && _pendingTaps > 0;
                    targetVersion = _targetVersion;
                }

                // An idle pointer should not allocate and scan video frames.
                if (activeSwipe is null && !pendingTap &&
                    (_settledVersion == targetVersion || (_actual is null && lastProbeVersion == targetVersion)))
                {
                    await Task.Delay(24, cancellation).ConfigureAwait(false);
                    continue;
                }
                var before = _capture();
                if (before is null)
                {
                    await Task.Delay(40, cancellation).ConfigureAwait(false);
                    continue;
                }

                if (_actual is null)
                {
                    // A click never sends a movement probe. After tracking is
                    // lost, suppress any automatic retry queued before it.
                    if (pendingTap &&
                        scheduledAutomaticRecoveryVersion == targetVersion)
                    {
                        lastProbeVersion = targetVersion;
                        scheduledAutomaticRecoveryVersion = -1;
                        reverseInitialRetry = false;
                    }
                    if (lastProbeVersion == targetVersion)
                    {
                        if (activeSwipe is not null)
                        {
                            activeSwipe = null;
                            _log("follow_visual_swipe_cancelled reason=unlocated");
                        }
                        await Task.Delay(40, cancellation).ConfigureAwait(false);
                        continue;
                    }
                    var automaticRetry =
                        scheduledAutomaticRecoveryVersion == targetVersion;
                    scheduledAutomaticRecoveryVersion = -1;
                    lastProbeVersion = targetVersion;
                    if ((!_calibrated || _fastRadius > 0) && before.Width >= 300 && before.Height >= 300)
                    {
                        _calibrated = true;
                        var match = await CalibrateAsync(before, target, cancellation).ConfigureAwait(false);
                        if (match is { } position)
                        {
                            _lastKnown = _actual = position;
                            consecutiveNoMotion = consecutiveFailures = stableObservations = 0;
                            continue;
                        }
                        if (_fastRadius > 0 || !_calibrated)
                        {
                            activeSwipe = null;
                            _log("follow_visual_acquire_failed");
                            CancelUnlocatedTaps();
                            continue;
                        }
                        before = _capture();
                        if (before == null) continue;
                    }
                    var probeCommand = _lastKnown is null
                        ? SelectInitialProbe(target)
                        : SelectRecoveryProbe(before.Width, before.Height,
                            _lastKnown.Value, target);
                    if (reverseInitialRetry && automaticRetry)
                        probeCommand = (-Math.Sign(probeCommand.Item1) * RecoveryProbeX,
                            -Math.Sign(probeCommand.Item2) * RecoveryProbeY);
                    reverseInitialRetry = false;
                    var probe = _mapCommand(probeCommand.Item1,
                        probeCommand.Item2);
                    if (!await _send(EncodeMove(probe.X, probe.Y, false),
                            cancellation).ConfigureAwait(false)) break;
                    var acquired = await ObserveMoveAsync(before, _lastKnown,
                        probeCommand, cancellation,
                        recovering: _lastKnown is not null).ConfigureAwait(false);
                    if (acquired is null)
                        acquired = await ObserveMoveAsync(before, _lastKnown,
                            probeCommand, cancellation,
                            recovering: _lastKnown is not null,
                            timeoutMs: 500, initialDelay: false).ConfigureAwait(false);
                    if (acquired is null)
                    {
                        _calibrated = false;
                        _log("follow_visual_acquire_failed");
                        CancelUnlocatedTaps();
                        lock (_gate)
                        {
                            if (_pendingTaps == 0 &&
                                lastAutomaticRecoveryVersion != _targetVersion)
                            {
                                lastAutomaticRecoveryVersion = _targetVersion;
                                scheduledAutomaticRecoveryVersion = _targetVersion;
                                reverseInitialRetry = true;
                                lastProbeVersion = -1;
                            }
                        }
                        await Task.Delay(Math.Min(1000, 150 * ++consecutiveFailures),
                            cancellation).ConfigureAwait(false);
                        continue;
                    }
                    consecutiveFailures = 0;
                    consecutiveNoMotion = 0;
                    stableObservations = 0;
                    _actual = (acquired.Value.X, acquired.Value.Y);
                    _lastKnown = _actual;
                    _log($"follow_visual_acquired position={acquired.Value.X:F1},{acquired.Value.Y:F1} confidence={acquired.Value.Confidence:F2}");
                    continue;
                }

                var targetPixels = (target.X * Math.Max(1, before.Width - 1),
                    target.Y * Math.Max(1, before.Height - 1));
                var errorX = targetPixels.Item1 - _actual.Value.X;
                var errorY = targetPixels.Item2 - _actual.Value.Y;
                var targetTolerance = PositionTolerancePixels;
                if (swipeHeld && activeSwipe is { } heldSwipe)
                {
                    var swipeDistanceX = (heldSwipe.End.X - heldSwipe.Start.X) *
                        Math.Max(1, before.Width - 1);
                    var swipeDistanceY = (heldSwipe.End.Y - heldSwipe.Start.Y) *
                        Math.Max(1, before.Height - 1);
                    targetTolerance = Math.Clamp(Math.Sqrt(
                            swipeDistanceX * swipeDistanceX +
                            swipeDistanceY * swipeDistanceY) * 0.12,
                        PositionTolerancePixels,
                        SwipeCompletionTolerancePixels);
                }
                if (Math.Abs(errorX) <= targetTolerance &&
                    Math.Abs(errorY) <= targetTolerance)
                {
                    fineCorrections = 0;
                    // The mouse can move while a BLE report/frame is in flight.
                    // Never click a position validated against an older target.
                    lock (_gate)
                    {
                        if (activeSwipe is null)
                        {
                            if (_target != target || (_pendingTaps > 0) != pendingTap ||
                                pendingTap && Environment.TickCount64 >= _tapDeadline) continue;
                            if (pendingTap) --_pendingTaps;
                            if (_settledVersion != targetVersion)
                            {
                                _settledVersion = targetVersion;
                                _log("follow_visual_settled");
                            }
                        }
                    }
                    if (activeSwipe is not null)
                    {
                        stableObservations = 0;
                        if (!swipeHeld)
                        {
                            if (!await _send([new(0, 0, 1)], cancellation)
                                    .ConfigureAwait(false)) break;
                            _sentPressed = true;
                            swipeHeld = true;
                            swipeDeadline = Environment.TickCount64 + 5000;
                            _log($"follow_visual_swipe_start kind={(activeSwipe.Value.IsBottomSystemGesture ? "system" : "regular")} position={_actual.Value.X:F1},{_actual.Value.Y:F1}");
                        }
                        else
                        {
                            if (!await ReleaseSwipeAsync().ConfigureAwait(false)) break;
                            _log($"follow_visual_swipe_complete position={_actual.Value.X:F1},{_actual.Value.Y:F1}");
                        }
                        continue;
                    }
                    if (pendingTap)
                    {
                        stableObservations = 0;
                        if (!await _send([new(0, 0, 1)], cancellation).ConfigureAwait(false)) break;
                        _sentPressed = true;
                        await Task.Delay(45, cancellation).ConfigureAwait(false);
                        if (!await _send([new(0, 0, 0)], cancellation).ConfigureAwait(false)) break;
                        _sentPressed = false;
                        _log($"follow_visual_click target={targetPixels.Item1:F1},{targetPixels.Item2:F1} actual={_actual.Value.X:F1},{_actual.Value.Y:F1}");
                    }
                    await Task.Delay(16, cancellation).ConfigureAwait(false);
                    continue;
                }

                var commandX = CalculateCorrection(errorX, _gainX);
                var commandY = CalculateCorrection(errorY, _gainY);
                if (_fastRadius > 0)
                {
                    // A single HID unit may jump across the entire tolerance
                    // window. Stop chasing an unreachable point and drop the tap.
                    if (fineTargetVersion != targetVersion ||
                        Math.Max(Math.Abs(errorX), Math.Abs(errorY)) > 16)
                        fineCorrections = 0;
                    fineTargetVersion = targetVersion;
                    if (++fineCorrections > 4)
                    {
                        if (swipeHeld && !await ReleaseSwipeAsync().ConfigureAwait(false)) break;
                        activeSwipe = null;
                        _actual = null;
                        lastProbeVersion = targetVersion;
                        CancelUnlocatedTaps();
                        _log("follow_visual_stalled reason=resolution");
                        continue;
                    }
                    // Faster reports accelerate more on iOS. Scale the vector
                    // together, allowing a longer step only in free movement.
                    var distance = Math.Sqrt(errorX * errorX + errorY * errorY);
                    var limit = swipeHeld ? 12 : 28;
                    var estimatedGain = _fastGain;
                    if (_fastGain >= 6)
                        estimatedGain = distance switch
                        {
                            < 38 => Math.Clamp(_fastGain * .8, 7, 8),
                            < 80 => Math.Clamp(_fastGain, 8, 9),
                            < 150 => Math.Clamp(_fastGain, 9.5, 10.5),
                            _ => Math.Max(_fastGain, Math.Min(14, 9 + distance / 90))
                        };
                    var divisor = Math.Max(estimatedGain, distance / limit);
                    int Axis(double error) => Math.Abs(error) <= targetTolerance ? 0 :
                        (int)Math.Round(error / divisor);
                    if (Math.Abs(errorX) < divisor * .5 && Math.Abs(errorY) < divisor * .5)
                        divisor = Math.Max(Math.Abs(errorX), Math.Abs(errorY));
                    commandX = Axis(errorX);
                    commandY = Axis(errorY);
                }
                if (commandX == 0 && commandY == 0)
                {
                    await Task.Delay(16, cancellation).ConfigureAwait(false);
                    continue;
                }
                var hid = _correctionTurns switch
                {
                    1 => _mapCommand(-commandY, commandX),
                    -1 => _mapCommand(commandY, -commandX),
                    _ => _mapCommand(commandX, commandY)
                };
                if (Environment.TickCount64 - lastStableObservationTick > 300)
                    stableObservations = 0;
                IReadOnlyList<BluetoothFollowReport> moves = _fastRadius > 0 && !swipeHeld
                    ? [new(hid.X, hid.Y, 0)]
                    : EncodeMove(hid.X, hid.Y, swipeHeld);
                if (!await _send(moves, cancellation).ConfigureAwait(false)) break;
                var prior = _actual.Value;
                var observed = await ObserveMoveAsync(before, prior,
                    (commandX, commandY), cancellation,
                    fastObservation: stableObservations >= 3).ConfigureAwait(false);
                var delayedObservation = observed is null;
                if (observed is null)
                {
                    // AirPlay can deliver the result after the first wait,
                    // especially during a fast mouse movement. Recheck the
                    // same HID move before sending any new movement.
                    observed = await ObserveMoveAsync(before, prior,
                        (commandX, commandY), cancellation,
                        timeoutMs: swipeHeld ? 500 : 300,
                        initialDelay: false).ConfigureAwait(false);
                }
                if (observed is null && !swipeHeld && _fastRadius == 0)
                {
                    // Complex or animated pages can hide the cursor change
                    // from a before/after template even though the HID move
                    // succeeded. Re-baseline on the newest frame and perform
                    // one bounded visual probe before declaring tracking lost.
                    var recoveryBefore = _capture();
                    if (recoveryBefore is not null)
                    {
                        var recoveryCommand = SelectRecoveryProbe(
                            recoveryBefore.Width, recoveryBefore.Height,
                            prior, target);
                        var recoveryHid = _mapCommand(recoveryCommand.X,
                            recoveryCommand.Y);
                        if (!await _send(EncodeMove(recoveryHid.X,
                                recoveryHid.Y, false), cancellation)
                                .ConfigureAwait(false)) break;
                        observed = await ObserveMoveAsync(recoveryBefore, prior,
                            recoveryCommand, cancellation, recovering: true,
                            timeoutMs: 500).ConfigureAwait(false);
                        if (observed is not null)
                        {
                            consecutiveFailures = 0;
                            consecutiveNoMotion = 0;
                            stableObservations = 0;
                            _actual = (observed.Value.X, observed.Value.Y);
                            _lastKnown = _actual;
                            _log($"follow_visual_recovered position={observed.Value.X:F1},{observed.Value.Y:F1} confidence={observed.Value.Confidence:F2}");
                            continue;
                        }
                    }
                }
                if (observed is null)
                {
                    stableObservations = 0;
                    _actual = null;
                    if (swipeHeld)
                    {
                        if (!await ReleaseSwipeAsync().ConfigureAwait(false)) break;
                        _log("follow_visual_swipe_cancelled reason=tracking_lost");
                    }
                    lock (_gate)
                    {
                        var latestPixels = (_target.X * Math.Max(1, before.Width - 1),
                            _target.Y * Math.Max(1, before.Height - 1));
                        var needsRecovery = Math.Abs(latestPixels.Item1 - prior.X) > 18 ||
                            Math.Abs(latestPixels.Item2 - prior.Y) > 18;
                        if (_pendingTaps == 0 && needsRecovery &&
                            lastAutomaticRecoveryVersion != _targetVersion)
                        {
                            lastAutomaticRecoveryVersion = _targetVersion;
                            scheduledAutomaticRecoveryVersion = _targetVersion;
                            lastProbeVersion = -1; // one bounded retry at this target
                        }
                        else
                        {
                            scheduledAutomaticRecoveryVersion = -1;
                            lastProbeVersion = _targetVersion;
                        }
                    }
                    _log("follow_visual_lost");
                    CancelUnlocatedTaps();
                    continue;
                }
                consecutiveFailures = 0;
                var movementX = observed.Value.X - prior.X;
                var movementY = observed.Value.Y - prior.Y;
                if (Math.Abs(movementX) < 0.75 && Math.Abs(movementY) < 0.75)
                {
                    stableObservations = 0;
                    if (++consecutiveNoMotion >= 2)
                    {
                        _actual = null;
                        if (swipeHeld)
                        {
                            if (!await ReleaseSwipeAsync().ConfigureAwait(false)) break;
                            _log("follow_visual_swipe_cancelled reason=stalled");
                        }
                        lock (_gate)
                        {
                            var latestPixels = (_target.X * Math.Max(1, before.Width - 1),
                                _target.Y * Math.Max(1, before.Height - 1));
                            var needsRecovery = Math.Abs(latestPixels.Item1 - prior.X) > 18 ||
                                Math.Abs(latestPixels.Item2 - prior.Y) > 18;
                            if (_pendingTaps == 0 && needsRecovery &&
                                lastAutomaticRecoveryVersion != _targetVersion)
                            {
                                lastAutomaticRecoveryVersion = _targetVersion;
                                scheduledAutomaticRecoveryVersion = _targetVersion;
                                lastProbeVersion = -1;
                            }
                            else
                            {
                                scheduledAutomaticRecoveryVersion = -1;
                                lastProbeVersion = _targetVersion;
                            }
                        }
                        _log("follow_visual_stalled");
                        CancelUnlocatedTaps();
                    }
                    continue;
                }
                consecutiveNoMotion = 0;
                if (observed.Value.Confidence >= 0.7 && !delayedObservation)
                {
                    stableObservations = Math.Min(3, stableObservations + 1);
                    lastStableObservationTick = Environment.TickCount64;
                }
                else stableObservations = 0;
                // A clamped cursor travels less than the HID command near an
                // edge; learning from that would inflate later corrections.
                if (!swipeHeld && observed.Value.Confidence >= 0.7 &&
                    IsInsideGainLearningArea(prior.X, observed.Value.X, before.Width) &&
                    Math.Abs(commandX) >= ReportStep && Math.Sign(movementX) == Math.Sign(commandX))
                {
                    var measuredGain = Math.Abs(movementX / commandX);
                    if (IsReliableGainSample(_gainX, measuredGain,
                            _gainSamplesX))
                    {
                        _gainX = UpdateGain(_gainX, measuredGain);
                        _gainSamplesX = Math.Min(8, _gainSamplesX + 1);
                    }
                }
                if (!swipeHeld && observed.Value.Confidence >= 0.7 &&
                    IsInsideGainLearningArea(prior.Y, observed.Value.Y, before.Height) &&
                    Math.Abs(commandY) >= ReportStep && Math.Sign(movementY) == Math.Sign(commandY))
                {
                    var measuredGain = Math.Abs(movementY / commandY);
                    if (IsReliableGainSample(_gainY, measuredGain,
                            _gainSamplesY))
                    {
                        _gainY = UpdateGain(_gainY, measuredGain);
                        _gainSamplesY = Math.Min(8, _gainSamplesY + 1);
                    }
                }
                if (_fastRadius > 0 && observed.Value.Confidence >= .64)
                {
                    var ratio = Math.Sqrt((movementX * movementX + movementY * movementY) /
                        (commandX * commandX + commandY * commandY));
                    if (ratio is > 3 and <= 16) _fastGain = .6 * _fastGain + .4 * ratio;
                }
                _actual = (observed.Value.X, observed.Value.Y);
                _lastKnown = _actual;
                var gain = _fastRadius > 0 ? $"{_fastGain:F3}" : $"{_gainX:F3},{_gainY:F3}";
                _log($"follow_visual_correct target={targetPixels.Item1:F1},{targetPixels.Item2:F1} actual={observed.Value.X:F1},{observed.Value.Y:F1} error={errorX:F1},{errorY:F1} command={commandX},{commandY} gain={gain} confidence={observed.Value.Confidence:F2}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _log($"follow_visual_failed error={error.GetType().Name}"); }
        finally
        {
            if (_sentPressed)
            {
                try
                {
                    _ = await _send([new(0, 0, 0)],
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _log($"follow_visual_release_failed error={error.GetType().Name}");
                }
            }
        }
    }

    private async Task<(double X, double Y)?> CalibrateAsync(VideoFrame before,
        (double X, double Y) target, CancellationToken cancellation)
    {
        // A hidden pointer or one clipped at a corner has no reliable
        // starting disc. Two shorter return strokes give us an interior
        // pair even if the first move ran into the edge of the display.
        int sx = target.X >= .5 ? 1 : -1, sy = target.Y >= .5 ? 1 : -1;
        BluetoothPointerMotionDetector.Probe? sideways = null;
        var probes = new[] { (-15 * sx, -12 * sy), (7 * sx, 6 * sy),
            (6 * sx, 5 * sy), (-5 * sx, 4 * sy), (6 * sx, -5 * sy) };
        bool sawRotation = false;
        for (int index = 0; index < probes.Length; index++)
        {
            if (index >= 3 && !sawRotation) break;
            var (dx, dy) = probes[index];
            var hid = _mapCommand(dx, dy);
            if (!await _send(EncodeMove(hid.X, hid.Y, false), cancellation).ConfigureAwait(false))
                throw new OperationCanceledException();
            var until = Environment.TickCount64 + 400;
            var earlyExit = Environment.TickCount64 + 155;
            int frames = 0;
            var latest = before;
            (double X, double Y)? candidate = null;
            await Task.Delay(45, cancellation).ConfigureAwait(false);
            while (Environment.TickCount64 < until)
            {
                await Task.Delay(8, cancellation).ConfigureAwait(false);
                var after = _capture();
                if (after == null || after.Timestamp100Ns <= latest.Timestamp100Ns) continue;
                latest = after;
                var fit = BluetoothPointerMotionDetector.MeasureFastMove(before, after, dx, dy, detectRotation: true);
                ++frames;
                if (fit is not { } found)
                {
                    // On a live stream, move on from a clipped or invisible
                    // first disc without waiting out the slow-stream deadline.
                    if (frames >= 4 && Environment.TickCount64 >= earlyExit && candidate == null &&
                        (index == 0 || !sawRotation && index == 1)) break;
                    candidate = null;
                    continue;
                }
                sawRotation |= found.Perpendicular;
                if (candidate is { } last && Math.Abs(found.X - last.X) < 1.5 && Math.Abs(found.Y - last.Y) < 1.5)
                {
                    // USB may keep portrait frame geometry while iOS rotates
                    // the HID axes. Two successive moves must share a disc to
                    // distinguish the two possible directions unambiguously.
                    _correctionTurns = 0;
                    if (found.Perpendicular)
                    {
                        if (sideways is not { } first)
                        {
                            sideways = found;
                            break;
                        }
                        bool clockwise = Math.Abs(first.X - found.OldX) < 2 && Math.Abs(first.Y - found.OldY) < 2;
                        bool counter = Math.Abs(first.OldX - found.X) < 2 && Math.Abs(first.OldY - found.Y) < 2;
                        if (clockwise == counter)
                        {
                            sideways = found;
                            break;
                        }
                        _correctionTurns = clockwise ? 1 : -1;
                        if (counter) found = found with { X = found.OldX, Y = found.OldY };
                    }
                    _fastRadius = found.Radius;
                    _fastGain = found.Gain;
                    _log($"follow_visual_acquired position={found.X:F1},{found.Y:F1} radius={_fastRadius:F1} gain={_fastGain:F2} turns={_correctionTurns}");
                    return (found.X, found.Y);
                }
                candidate = (found.X, found.Y);
            }
            before = latest;
        }
        if (sawRotation) _calibrated = false;
        return null;
    }

    private async Task<BluetoothPointerObservation?> ObserveMoveAsync(
        VideoFrame before, (double X, double Y)? previous, (int X, int Y) command,
        CancellationToken cancellation, bool recovering = false,
        int timeoutMs = 650, bool initialDelay = true,
        bool fastObservation = false)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var lastTimestamp = before.Timestamp100Ns;
        BluetoothPointerObservation? tentative = null;
        if (initialDelay)
            await Task.Delay(_fastRadius > 0 ? 38 : fastObservation ? 25 : 60, cancellation)
                .ConfigureAwait(false);
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(_fastRadius > 0 ? 5 : 16, cancellation).ConfigureAwait(false);
            var after = _capture();
            if (after is null || after.Timestamp100Ns <= lastTimestamp) continue;
            lastTimestamp = after.Timestamp100Ns;
            if (_fastRadius > 0 && previous is { } point)
            {
                var fast = BluetoothPointerMotionDetector.TrackFastMove(before, after, point, command, _fastRadius, _fastGain);
                if (fast is { } located && tentative is { } prior && Math.Abs(prior.X - located.X) <= 1 &&
                    Math.Abs(prior.Y - located.Y) <= 1) return located;
                tentative = fast;
                continue;
            }
            var observation = _detector.Detect(before, after, previous, command);
            if (observation is { Confidence: >= 0.35 } measured &&
                (previous is null || (recovering
                    ? IsPlausibleRecoveryObservation(previous.Value, measured)
                    : IsPlausibleObservation(previous.Value,
                        measured, command))) &&
                (previous is null || recovering ||
                 IsPlausibleLearnedMotion(previous.Value, measured, command,
                     _gainX, _gainY, _gainSamplesX, _gainSamplesY)))
            {
                if (measured.Confidence >= 0.7) return measured;
                if (tentative is { } earlier &&
                    IsRepeatedTentative(earlier, measured))
                    return measured;
                tentative = measured;
            }
            else tentative = null;
        }
        return null;
    }

    internal static bool IsRepeatedTentative(BluetoothPointerObservation first,
        BluetoothPointerObservation second) =>
        Math.Abs(first.X - second.X) <= 6 &&
        Math.Abs(first.Y - second.Y) <= 6;

    private static double UpdateGain(double current, double measured) =>
        measured is < 0.03 or > 3.0 ? current :
            Math.Clamp(current * 0.70 + measured * 0.30, 0.03, 3.0);

    internal static bool IsReliableGainSample(double current, double measured,
        int samples) => measured is >= 0.03 and <= 3.0 &&
        (samples < 2 || measured >= current * 0.55 &&
         measured <= current * 1.80);

    internal static int CalculateCorrection(double error, double gain)
    {
        var command = Math.Clamp((int)Math.Round(error / gain),
            -MaximumCorrection, MaximumCorrection);
        // iOS moves small HID reports almost one screen pixel per count even
        // when long moves have a lower learned gain. Do not double a final
        // correction and bounce across the target.
        if (Math.Abs(error) <= 24)
        {
            var smoothLimit = Math.Max(1,
                (int)Math.Ceiling(Math.Abs(error) * 1.20));
            command = Math.Clamp(command, -smoothLimit, smoothLimit);
        }
        return command;
    }

    internal static bool IsInsideGainLearningArea(double before, double after,
        uint extent) => before >= 12 && after >= 12 &&
        before <= extent - 13 && after <= extent - 13;

    internal static bool IsPlausibleLearnedMotion(
        (double X, double Y) previous, BluetoothPointerObservation measured,
        (int X, int Y) command, double gainX, double gainY,
        int gainSamplesX, int gainSamplesY)
    {
        static bool Axis(double movement, int command, double gain, int samples,
            bool highConfidence)
        {
            // A confident false match can corrupt gain before four samples.
            // Two real samples already bound a large jump; uncertain matches
            // keep the stricter four-sample learning requirement.
            if (samples < (highConfidence ? 2 : 4) ||
                Math.Abs(command) < 16) return true;
            var expected = command * gain;
            // An edge can clip a real move, but a move much larger than the
            // learned response is usually a similarly colored UI element.
            if (highConfidence)
                return Math.Abs(movement) <= Math.Abs(expected) * 1.7 + 4;
            return Math.Abs(movement - expected) <=
                Math.Max(8, Math.Abs(expected) * 0.55);
        }
        var highConfidence = measured.Confidence >= 0.7;
        return Axis(measured.X - previous.X, command.X, gainX, gainSamplesX,
                   highConfidence) &&
            Axis(measured.Y - previous.Y, command.Y, gainY, gainSamplesY,
                highConfidence);
    }

    internal static bool IsPlausibleObservation((double X, double Y) previous,
        BluetoothPointerObservation measured, (int X, int Y) command)
    {
        var dx = measured.X - previous.X;
        var dy = measured.Y - previous.Y;
        static double Limit(int value) => Math.Abs(value) <= 16
            ? Math.Max(6, Math.Abs(value) * 1.5 + 3)
            : Math.Max(10, Math.Abs(value) * 2.5 + 8);
        if (Math.Abs(dx) > Limit(command.X) ||
            Math.Abs(dy) > Limit(command.Y))
            return false;
        return (Math.Abs(command.X) < 3 || dx * Math.Sign(command.X) >= -2) &&
            (Math.Abs(command.Y) < 3 || dy * Math.Sign(command.Y) >= -2);
    }

    internal static bool IsPlausibleRecoveryObservation(
        (double X, double Y) lastKnown, BluetoothPointerObservation measured) =>
        Math.Abs(measured.X - lastKnown.X) <= 112 &&
        Math.Abs(measured.Y - lastKnown.Y) <= 112;

    internal static (int X, int Y) SelectRecoveryProbe(uint width, uint height,
        (double X, double Y) lastKnown, (double X, double Y) target)
    {
        static int Direction(double position, double targetPixels, double span) =>
            targetPixels >= span * 0.75 || position >= span * 0.75 ? -1 :
            targetPixels <= span * 0.25 || position <= span * 0.25 ? 1 :
            targetPixels >= position ? 1 : -1;
        var targetX = target.X * Math.Max(1, width - 1);
        var targetY = target.Y * Math.Max(1, height - 1);
        var normalizedX = Math.Abs(targetX - lastKnown.X) /
            Math.Max(1, width);
        var normalizedY = Math.Abs(targetY - lastKnown.Y) /
            Math.Max(1, height);
        // A diagonal recovery probe is visible as a down/right flash before
        // the controller corrects it back. One dominant-axis move is enough
        // to reveal the pointer and keeps recovery visually continuous.
        return normalizedX >= normalizedY
            ? (RecoveryProbeX * Direction(lastKnown.X, targetX, width), 0)
            : (0, RecoveryProbeY * Direction(lastKnown.Y, targetY, height));
    }

    internal static (int X, int Y) SelectInitialProbe(
        (double X, double Y) target) =>
        (target.X >= 0.75 ? -ProbeX : ProbeX,
            target.Y >= 0.75 ? -ProbeY : ProbeY);

    internal static IReadOnlyList<BluetoothFollowReport> EncodeMove(int dx,
        int dy, bool pressed)
    {
        var steps = Math.Max(1, (Math.Max(Math.Abs(dx), Math.Abs(dy)) +
            ReportStep - 1) / ReportStep);
        var result = new List<BluetoothFollowReport>(steps);
        var sentX = 0;
        var sentY = 0;
        for (var index = 1; index <= steps; ++index)
        {
            var nextX = (int)Math.Round((double)dx * index / steps);
            var nextY = (int)Math.Round((double)dy * index / steps);
            result.Add(new(nextX - sentX, nextY - sentY,
                (byte)(pressed ? 1 : 0)));
            sentX = nextX;
            sentY = nextY;
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        Task? loop;
        lock (_gate) loop = _loop;
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _cancellation.Dispose();
    }
}
