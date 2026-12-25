using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

internal sealed record OcrWorkflow(string[] Steps, int Timeout, double X, double Y, double Width, double Height)
{
    public bool Valid => Steps is { Length: >= 1 and <= 30 } &&
        Steps.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 100 && !s.Any(char.IsControl)) &&
        Timeout is >= 1 and <= 300 && X >= 0 && Y >= 0 && Width > 0 && Height > 0 &&
        X + Width <= 1.000001 && Y + Height <= 1.000001;

    internal static VideoFrame DecodePng(byte[] png)
    {
        using var stream = new System.IO.MemoryStream(png, false);
        var bitmap = new FormatConvertedBitmap(BitmapFrame.Create(stream,
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad), PixelFormats.Bgra32, null, 0);
        var stride = checked(bitmap.PixelWidth * 4);
        var pixels = new byte[checked(stride * bitmap.PixelHeight)];
        bitmap.CopyPixels(pixels, stride, 0);
        return new VideoFrame((uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, (uint)stride, 0, pixels);
    }

    internal static async Task<Point?> LocatePngAsync(byte[] png, string query, CancellationToken cancellation)
    {
        var frame = DecodePng(png);
        var page = await ScreenTextRecognition.ReadPageAsync(frame, cancellation, query);
        var flow = new OcrWorkflow([query], 10, 0, 0, 1, 1);
        return flow.FindUnique(page, query, frame.Width, frame.Height) is Rect r
            ? new Point((r.Left + r.Width / 2) / frame.Width, (r.Top + r.Height / 2) / frame.Height) : null;
    }

    // Construct complete labels before filtering by the selection. A crop
    // must never turn "不允许" into an actionable "允许".
    internal sealed record Label(string Text, Rect Bounds);

    private static IEnumerable<Label> Labels(ScreenTextPage page)
    {
        int lineStart = 0, wordIndex = 0;
        while (lineStart < page.Text.Length)
        {
            var end = page.Text.IndexOf('\n', lineStart);
            if (end < 0) end = page.Text.Length;
            var start = lineStart;
            var bounds = Rect.Empty;
            while (wordIndex < page.Words.Count && page.Words[wordIndex].Start < end)
            {
                var word = page.Words[wordIndex++];
                // OCR may put separate, widely spaced buttons on one line.
                // Treat ordinary spaces and tightly spaced glyphs as one label.
                if (!bounds.IsEmpty && word.Bounds.Left - bounds.Right > 1.4 * Math.Max(bounds.Height, word.Bounds.Height) &&
                    word.Start > start && char.IsWhiteSpace(page.Text[word.Start - 1]))
                {
                    yield return new(page.Text[start..word.Start].Trim(), bounds);
                    start = word.Start;
                    bounds = Rect.Empty;
                }
                bounds.Union(word.Bounds);
            }
            if (!bounds.IsEmpty) yield return new(page.Text[start..end].Trim(), bounds);
            lineStart = end + 1;
        }
    }

    internal Label? FindLabel(ScreenTextPage page, string phrase, uint w, uint h, bool exact,
        out bool ambiguous, out string? partial)
    {
        ambiguous = false;
        partial = null;
        var region = new Rect(X * w, Y * h, Width * w, Height * h);
        Label? found = null;
        foreach (var label in Labels(page))
        {
            if (!region.Contains(label.Bounds) || !label.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase)) continue;
            if (!label.Text.Equals(phrase, StringComparison.OrdinalIgnoreCase))
            {
                partial ??= label.Text;
                if (exact) continue;
            }
            if (found != null) { ambiguous = true; return null; }
            found = label;
        }
        return found;
    }

    internal Rect? FindUnique(ScreenTextPage page, string phrase, uint w, uint h)
        => FindUnique(page, phrase, w, h, out _);

    internal Rect? FindUnique(ScreenTextPage page, string phrase, uint w, uint h, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(phrase)) return null;
        var region = new Rect(X * w, Y * h, Width * w, Height * h);
        Rect? result = null;
        for (int offset = 0; offset < page.Text.Length; offset++)
        {
            offset = page.Text.IndexOf(phrase, offset, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) break;
            var hit = Rect.Empty;
            foreach (var word in page.Words)
                if (word.Start < offset + phrase.Length && word.End > offset)
                    hit.Union(word.Bounds);
            if (hit.IsEmpty || !region.Contains(hit)) continue;
            if (result != null) { ambiguous = true; return null; }
            result = hit;
        }
        return result;
    }
}
