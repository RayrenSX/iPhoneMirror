using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace IPhoneMirror.App.Services;

// Manual transfers only change the destination clipboard. They do not issue
// Copy/Paste keystrokes or require the background text monitor to be enabled.
internal static class ManualClipboardTransfer
{
    internal static async Task<string> CopyAsync(bool pull, Func<bool> allowImage,
        Func<bool> current, Func<bool> clipboardUnchanged,
        Func<string, string?, Func<bool>, Task<string?>> request,
        Func<string> readText, Action<string> writeText, Func<BitmapSource?> readImage, Action<BitmapSource> writeImage)
    {
        bool Ready() => current() && clipboardUnchanged();
        bool ImageReady() => Ready() && allowImage();
        if (!Ready()) return "ManualClipboardChanged";
        if (!pull)
        {
            if (allowImage() && readImage() is { } image)
            {
                if (!ImageReady()) return "ManualClipboardChanged";
                await request("write_image", EncodeImage(image), ImageReady);
                return current() ? "ImageDone" : "ManualClipboardChanged";
            }
            var text = await ClipboardTextReader.ReadAsync(readText, Ready);
            if (!Ready()) return "ManualClipboardChanged";
            if (string.IsNullOrEmpty(text)) return "ManualClipboardEmpty";
            if (Encoding.UTF8.GetByteCount(text) > 65536) return "ClipboardTextTooLarge";
            await request("write_clipboard", text, Ready);
            return current() ? "ManualTextDone" : "ManualClipboardChanged";
        }

        if (allowImage())
        {
            var payload = await request("read_image", null, ImageReady);
            if (!Ready()) return "ManualClipboardChanged";
            if (!string.IsNullOrEmpty(payload))
            {
                var image = DecodeImage(payload);
                if (!ImageReady()) return "ManualClipboardChanged";
                writeImage(image);
                return "ImageDone";
            }
        }
        var value = await request("read_clipboard", null, Ready);
        if (!Ready()) return "ManualClipboardChanged";
        if (string.IsNullOrEmpty(value)) return "ManualClipboardEmpty";
        writeText(value);
        return "ManualTextDone";
    }

    internal static string EncodeImage(BitmapSource image)
    {
        var (type, data) = ClipboardImageCodec.EncodeForDevice(image, out _);
        return type + ":" + Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');
    }

    internal static BitmapSource DecodeImage(string payload)
    {
        var parts = payload.Split(':', 2);
        if (parts.Length != 2 || parts[0] is not ("public.png" or "public.jpeg")) throw new InvalidDataException();
        return ClipboardImageCodec.Decode(Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/')));
    }
}
