using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

internal static class BackButtonRecognition
{
    internal static (double X, double Y)? Find(VideoFrame frame, bool tablet)
    {
        ScreenshotService.ValidateFrame(frame);
        var width = (int)frame.Width;
        var height = (int)frame.Height;
        var unit = Math.Min(width, height);
        if (unit < 240) return null;
        var top = (int)(unit * .055);
        var bottom = (int)(unit * (tablet ? .15 : .25));
        var left = (int)(unit * .008);
        var right = (int)(unit * .16);
        var match = FindInCorner(frame, left, right, top, bottom, unit, tablet);
        if (tablet && FindSidebarBoundary(frame) is { } sidebar)
        {
            var detailMatch = FindInCorner(frame, sidebar, sidebar + right, top, bottom, unit, tablet);
            if (detailMatch.Count > 0)
                match = (match.Count + detailMatch.Count, detailMatch.Center);
        }
        return match.Count == 1
            ? (match.Center.X / width, match.Center.Y / height)
            : null;
    }

    // On an iPad, the detail pane may have its own leading edge. Require a
    // consistent vertical boundary before searching inside the page.
    private static int? FindSidebarBoundary(VideoFrame frame)
    {
        var width = (int)frame.Width;
        var height = (int)frame.Height;
        var offset = Math.Max(2, width / 220);
        var bestScore = 0;
        int? boundary = null;
        for (var x = width / 5; x < width * .45; x += offset)
        {
            var differences = 0;
            var consistent = 0;
            for (var row = 2; row <= 8; row++)
            {
                var y = row * height / 12;
                var difference = Luma(frame, x + offset, y) - Luma(frame, x - offset, y);
                differences += difference;
                if (Math.Abs(difference) >= 7) consistent++;
            }
            if (consistent < 6 || Math.Abs(differences) <= Math.Max(45, bestScore)) continue;
            bestScore = Math.Abs(differences);
            boundary = x;
        }
        return boundary;
    }

    private static (int Count, (double X, double Y) Center) FindInCorner(
        VideoFrame frame, int left, int right, int top, int bottom, int unit, bool tablet)
    {
        var columns = right - left;
        var rows = bottom - top;
        var visited = new bool[columns * rows];
        var pending = new List<int>();
        var count = 0;
        (double X, double Y) center = default;
        var minHeight = Math.Max(7, (int)(unit * (tablet ? .014 : .025)));
        var maxHeight = (int)(unit * (tablet ? .045 : .065));
        foreach (var dark in new[] { true, false })
        {
            Array.Clear(visited);
            for (var index = 0; index < visited.Length; index++)
            {
                if (!Visit(index)) continue;
                var minX = columns;
                var maxX = 0;
                var minY = rows;
                var maxY = 0;
                for (var cursor = 0; cursor < pending.Count; cursor++)
                {
                    var pixel = pending[cursor];
                    var x = pixel % columns;
                    var y = pixel / columns;
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                    if (x > 0) Visit(pixel - 1);
                    if (x < columns - 1) Visit(pixel + 1);
                    if (y > 0) Visit(pixel - columns);
                    if (y < rows - 1) Visit(pixel + columns);
                }
                var glyphWidth = maxX - minX + 1;
                var glyphHeight = maxY - minY + 1;
                if (minX > 0 && maxX < columns - 1 && minY > 0 && maxY < rows - 1 &&
                    glyphHeight >= minHeight && glyphHeight <= maxHeight &&
                    glyphWidth >= glyphHeight * .42 && glyphWidth <= glyphHeight * .82 &&
                    IsChevron(pending, columns, minY, glyphWidth, glyphHeight) &&
                    HasContrast(frame, left + minX, left + maxX, top + minY, top + maxY, dark))
                {
                    center = (left + (minX + maxX + 1) / 2.0, top + (minY + maxY + 1) / 2.0);
                    count++;
                }
                pending.Clear();
            }

            bool Visit(int index)
            {
                if (visited[index]) return false;
                visited[index] = true;
                var luma = Luma(frame, left + index % columns, top + index / columns);
                if (dark ? luma >= 150 : luma <= 180) return false;
                pending.Add(index);
                return true;
            }
        }
        return (count, center);
    }

    private static bool IsChevron(List<int> pixels, int stride, int top, int width, int height)
    {
        // A left chevron has narrow arms and symmetric top/bottom strokes.
        // Measuring five strips rejects digits, straight lines and right arrows.
        if (pixels.Count < width * height * .17 || pixels.Count > width * height * .62)
            return false;
        Span<int> sums = stackalloc int[5];
        Span<int> counts = stackalloc int[5];
        sums.Clear();
        counts.Clear();
        foreach (var pixel in pixels)
        {
            var strip = (pixel / stride - top) * 5 / height;
            sums[strip] += pixel % stride;
            counts[strip]++;
        }
        Span<double> centers = stackalloc double[5];
        for (var i = 0; i < centers.Length; i++)
        {
            if (counts[i] == 0) return false;
            centers[i] = (double)sums[i] / counts[i];
        }
        return centers[0] - centers[2] > width * .4 &&
            centers[4] - centers[2] > width * .4 &&
            centers[1] - centers[2] > width * .12 &&
            centers[3] - centers[2] > width * .12 &&
            Math.Abs(centers[0] - centers[4]) < width * .2 &&
            Math.Abs(centers[1] - centers[3]) < width * .22;
    }

    private static bool HasContrast(VideoFrame frame, int left, int right, int top, int bottom, bool dark)
    {
        var centerY = (top + bottom) / 2;
        var padding = Math.Max(2, (right - left) / 3);
        // Reject glyphs on textured backgrounds and tightly adjoining symbols.
        var before = Luma(frame, Math.Max(0, left - padding), centerY);
        var after = Luma(frame, right + padding, centerY);
        return Math.Abs(before - after) < 32 && (dark
            ? Math.Min(before, after) > 178
            : Math.Max(before, after) < 140);
    }

    private static int Luma(VideoFrame frame, int x, int y)
    {
        var index = y * (int)frame.Stride + x * 4;
        var pixels = frame.Pixels;
        return (pixels[index] * 29 + pixels[index + 1] * 150 + pixels[index + 2] * 77) >> 8;
    }
}
