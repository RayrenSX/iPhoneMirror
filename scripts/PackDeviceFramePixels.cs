#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false

using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;

string sourceDirectory = args[0];
string outputDirectory = args[1];
Directory.CreateDirectory(outputDirectory);

// Pack the same pixel formats the preview renderer consumes. Each asset can
// be decompressed individually when its finish or display is selected.
Parallel.ForEach(Directory.EnumerateFiles(sourceDirectory, "*.png"),
    new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) }, path =>
    {
        string asset = Path.GetFileNameWithoutExtension(path);
        var format = asset.EndsWith("-screen", StringComparison.Ordinal) ? PixelFormats.Gray8 : PixelFormats.Pbgra32;
        using var stream = File.OpenRead(path);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var converted = new FormatConvertedBitmap(frame, format, null, 0);
        int stride = checked(frame.PixelWidth * (format.BitsPerPixel / 8));
        var pixels = new byte[checked(stride * frame.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);

        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(pixels.Length)];
        if (!BrotliEncoder.TryCompress(pixels, compressed, out int size, quality: 9, window: 22))
            throw new InvalidDataException($"Could not compress {path}.");

        string destination = Path.Combine(outputDirectory, asset + ".br");
        string temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new BinaryWriter(File.Create(temporaryPath)))
            {
                output.Write(frame.PixelWidth);
                output.Write(frame.PixelHeight);
                output.Write(compressed.AsSpan(0, size));
            }
            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    });
