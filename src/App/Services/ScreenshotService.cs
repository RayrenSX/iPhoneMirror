using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Interop;

namespace IPhoneMirror.App.Services;

internal enum ScreenshotAction { SaveAs, Copy, QuickSave }

internal static class ScreenshotService
{
    private static long _sequence;

    internal static string CreateDefaultPath(string? directory = null)
    {
        directory ??= Environment.GetFolderPath(Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolderOption.DoNotVerify);
        var sequence = Interlocked.Increment(ref _sequence);
        return Path.Combine(directory,
            $"Mirract-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{sequence:D3}.png");
    }

    internal static string CapturePng(Func<VideoFrame?> frameProvider, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(frameProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        return SavePng(CaptureBitmap(frameProvider), destinationPath);
    }

    internal static BitmapSource CaptureBitmap(Func<VideoFrame?> frameProvider) =>
        CreateBitmap(frameProvider() ?? throw new InvalidOperationException(LocalizationService.Get("ScreenshotNoFrame")));

    internal static byte[] EncodePng(VideoFrame frame)
    {
        using var stream = new MemoryStream();
        WritePng(CreateBitmap(frame), stream);
        return stream.ToArray();
    }

    internal static BitmapSource CreateBitmap(VideoFrame frame)
    {
        ValidateFrame(frame);
        var required = (ulong)frame.Stride * frame.Height;
        // NativeCore reuses its copy buffer. Own this frame before another
        // preview/screenshot request can overwrite it.
        var pixels = frame.Pixels.AsSpan(0, (int)required).ToArray();
        var bitmap = BitmapSource.Create(
            checked((int)frame.Width), checked((int)frame.Height),
            96, 96, PixelFormats.Bgra32, null, pixels, checked((int)frame.Stride));
        bitmap.Freeze();

        return bitmap;
    }

    internal static void ValidateFrame(VideoFrame frame)
    {
        var required = (ulong)frame.Stride * frame.Height;
        if (frame.Width == 0 || frame.Height == 0 || frame.Width > int.MaxValue ||
            frame.Height > int.MaxValue || frame.Stride < (ulong)frame.Width * 4U ||
            required > int.MaxValue || (ulong)frame.Pixels.Length < required)
        {
            throw new InvalidDataException(LocalizationService.Get("ScreenshotInvalidFrame"));
        }
    }

    internal static string CaptureVisualPng(FrameworkElement visual, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        return SavePng(CaptureVisual(visual), destinationPath);
    }

    internal static BitmapSource CaptureVisual(FrameworkElement visual)
    {
        ArgumentNullException.ThrowIfNull(visual);
        visual.UpdateLayout();
        var width = checked((int)Math.Ceiling(visual.ActualWidth));
        var height = checked((int)Math.Ceiling(visual.ActualHeight));
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException(LocalizationService.Get("ScreenshotNoFrame"));

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    internal static string SavePng(BitmapSource bitmap, string destinationPath, bool overwrite = true) =>
        Save(bitmap, destinationPath, overwrite, jpeg: false);

    internal static string SaveScreenshot(BitmapSource bitmap, string destinationPath, bool overwrite)
    {
        var extension = Path.GetExtension(destinationPath);
        var jpeg = extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        if (!jpeg && !extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalizationService.Get("ScreenshotInvalidFormat"));
        return Save(bitmap, destinationPath, overwrite, jpeg);
    }

    private static string Save(BitmapSource bitmap, string destinationPath, bool overwrite, bool jpeg)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath) ?? fullPath;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".screenshot-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                if (jpeg)
                {
                    var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
                    encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0)));
                    encoder.Save(output);
                }
                else WritePng(bitmap, output);
            }
            File.Move(temporaryPath, fullPath, overwrite);
            created = false;
            return fullPath;
        }
        finally { if (created) RemoveTemporaryScreenshot(temporaryPath); }
    }

    private static void RemoveTemporaryScreenshot(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { DiagnosticLogger.Warning("screenshot", "temporary_cleanup_failed", ("type", error.GetType().Name)); }
    }
    private static void WritePng(BitmapSource bitmap, Stream output)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
    }

}
