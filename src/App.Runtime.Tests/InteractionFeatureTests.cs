using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static int RunInteractionChecks(string output)
    {
        Directory.CreateDirectory(output);
        var page = new ScreenTextPage([("Verify", new[] { ("Verify", new Rect(20, 20, 30, 20)) }),
            ("Verify", new[] { ("Verify", new Rect(20, 60, 30, 20)) })]);
        var job = new OcrWorkflow(["Verify"], 5, 0, 0, 1, 1);
        InteractionAssert(job.FindUnique(page, "Verify", 100, 100) == null, "Ambiguous OCR");
        InteractionAssert((job with { Height = .5 }).FindUnique(page, "Verify", 100, 100)?.Y == 20, "Region OCR");
        var negative = new ScreenTextPage([("不允许", new[] { ("不", new Rect(10, 10, 12, 16)), ("允许", new Rect(22, 10, 24, 16)) })]);
        InteractionAssert(job.FindLabel(negative, "允许", 100, 100, true, out _, out var partial) == null &&
            partial == "不允许", "A negative label was accepted for tapping");
        InteractionAssert(job.FindLabel(negative, "允许", 100, 100, false, out _, out _)?.Text == "不允许",
            "Waiting must still support substrings");
        InteractionAssert((job with { X = .21, Width = .79 }).FindLabel(negative, "允许", 100, 100, true, out _, out _) == null,
            "Cropping removed the negative prefix");
        var choices = new ScreenTextPage([("不允许 允许", new[] { ("不允许", new Rect(5, 10, 30, 12)), ("允许", new Rect(70, 10, 20, 12)) })]);
        InteractionAssert(job.FindLabel(choices, "允许", 100, 100, true, out _, out _)?.Bounds.X == 70, "Wrong button");
        InteractionAssert(job.FindLabel(page, "Verify", 100, 100, true, out var duplicate, out _) == null && duplicate,
            "Duplicate labels must not trigger a tap");
        InteractionAssert(!(job with { Timeout = -1 }).Valid, "Timeout bounds");
        var test = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
        var (uti, bytes) = ClipboardImageCodec.EncodeForDevice(test, out _);
        InteractionAssert(uti == "public.png" && ClipboardImageCodec.Decode(bytes).PixelWidth == 2, "Clipboard image");
        var noisy = new byte[1000 * 725 * 4];
        new Random(1219).NextBytes(noisy);
        for (var i = 3; i < noisy.Length; i += 4) noisy[i] = 255;
        var large = BitmapSource.Create(1000, 725, 96, 96, PixelFormats.Bgra32, null, noisy, 4000);
        var originalPng = ClipboardImageCodec.EncodePng(large);
        InteractionAssert(originalPng.Length > 1024 * 1024 && originalPng.Length < ClipboardImageCodec.MaxDeviceImageBytes &&
            ClipboardImageCodec.Decode(originalPng).PixelHeight == 725, "Large incoming PNG was rejected.");
        var outbound = ManualClipboardTransfer.EncodeImage(large);
        var restored = ManualClipboardTransfer.DecodeImage(outbound);
        InteractionAssert(outbound.StartsWith("public.jpeg:") &&
            Convert.FromBase64String(outbound.Split(':')[1].Replace('-', '+').Replace('_', '/')).Length <= ClipboardImageCodec.MaxInlineImageBytes &&
            restored.PixelWidth == 1000 && restored.PixelHeight == 725,
            "Oversize images need a readable inline payload without unnecessary resizing.");
        CheckManualClipboardTransfer().GetAwaiter().GetResult();
        TestContinuousInput(output).GetAwaiter().GetResult();
        Console.WriteLine("PASS image codec, OCR ambiguity, regions, pinch, joystick and camera lock");
        return 0;
    }

    private static async Task CheckManualClipboardTransfer()
    {
        var calls = new List<string>();
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 10, 20, 30, 255 }, 4);
        var enabled = false;
        var current = true;
        var unchanged = true;
        var local = "  中文\n✓  ";
        var remote = "";
        BitmapSource? localImage = null;
        string? remoteImage = null;
        Action? duringRead = null;
        Task<string> Transfer(bool pull)
        {
            calls.Clear();
            return ManualClipboardTransfer.CopyAsync(pull, () => enabled, () => current, () => unchanged,
                (kind, value, valid) =>
                {
                    InteractionAssert(valid(), "Attempted clipboard request after revocation");
                    calls.Add(kind);
                    switch (kind)
                    {
                        case "read_image": return Task.FromResult(remoteImage);
                        case "read_clipboard": duringRead?.Invoke(); return Task.FromResult<string?>(remote);
                        case "write_image": remoteImage = value; break;
                        case "write_clipboard": remote = value!; break;
                        default: throw new InvalidOperationException("Manual copy must never paste");
                    }
                    return Task.FromResult<string?>(null);
                }, () => local, s => local = s, () => localImage, b => localImage = b);
        }
        InteractionAssert(await Transfer(false) == "ManualTextDone" && remote == local &&
            calls.SequenceEqual(["write_clipboard"]), "Text push while images disabled");
        local = "";
        InteractionAssert(await Transfer(true) == "ManualTextDone" && local == remote &&
            calls.SequenceEqual(["read_clipboard"]), "Text pull while images disabled");
        enabled = true;
        InteractionAssert(await Transfer(true) == "ManualTextDone" && calls.SequenceEqual(["read_image", "read_clipboard"]),
            "Text fallback when images are allowed");
        localImage = image;
        InteractionAssert(await Transfer(false) == "ImageDone" && calls.SequenceEqual(["write_image"]), "Image push");
        localImage = null;
        InteractionAssert(await Transfer(true) == "ImageDone" && localImage?.PixelWidth == 1 &&
            calls.SequenceEqual(["read_image"]), "Image pull");
        enabled = false;
        local = "new";
        duringRead = () => unchanged = false;
        InteractionAssert(await Transfer(true) == "ManualClipboardChanged" && local == "new", "New clipboard overwritten");
        unchanged = true;
        duringRead = () => current = false;
        InteractionAssert(await Transfer(true) == "ManualClipboardChanged" && local == "new", "Stale device clipboard accepted");
        current = true;
        local = new string('文', 22000);
        InteractionAssert(await Transfer(false) == "ClipboardTextTooLarge" && calls.Count == 0, "UTF-8 limit");
        local = "";
        InteractionAssert(await Transfer(false) == "ManualClipboardEmpty" && calls.Count == 0, "Empty clipboard erased destination");
        Console.WriteLine("PASS manual clipboard: Unicode text both ways, image priority, no paste, empty/large input and stale guards");
    }

    private static async Task TestContinuousInput(string output)
    {
        var sw = Stopwatch.StartNew();
        var events = new List<object[]>();
        object Point(int pointerId, string action, double normalizedX, double normalizedY) =>
            new { pointerId, action, normalizedX, normalizedY };
        void Record(params object[] points)
        {
            lock (events) events.Add([sw.ElapsedMilliseconds, points]);
        }
        var zoom = new WheelPinchZoom(new("preview", () => true, (a, x, y, radius, token) =>
        {
            Record(Point(1, a, x - radius, y), Point(2, a, x + radius, y));
            return Task.CompletedTask;
        }), .5, .5);
        zoom.AddDelta(360);
        await zoom.Completion;
        InteractionAssert(events.Count == 8, "Incomplete pinch");
        File.WriteAllText(Path.Combine(output, "pinch.json"), JsonSerializer.Serialize(events));
        events.Clear();
        var live = new HashSet<int>();
        var max = 0;
        MappedTouchRoute Route(int id) => new("preview", () => true, (a, x, y, token) =>
        {
            lock (events)
            {
                if (a == "down") live.Add(id);
                if (a == "up") live.Remove(id);
                max = Math.Max(max, live.Count);
                Record(Point(id, a, x, y));
            }
            return Task.CompletedTask;
        }, (x, y) => (x, y));
        var locked = false;
        await using var stick = new VirtualJoystickController(() => Route(3), new());
        await using var look = new RelativeMouseLookController(() => Route(4), (v, _) => locked = v, new());
        sw.Restart();
        stick.HandleKey(0x57, true);
        stick.HandleKey(0x44, true);
        await Task.Delay(110);
        look.Lock(1);
        for (int i = 0; i < 7; i++)
        {
            look.AccumulateRawMouse(1, 0, 30, 10, 1920, 1080);
            await Task.Delay(17);
        }
        await look.UnlockAsync();
        await stick.ReleaseAsync();
        InteractionAssert(max == 2 && !locked && live.Count == 0, "Concurrent game touches were not released");
        File.WriteAllText(Path.Combine(output, "game.json"), JsonSerializer.Serialize(events));
    }

    private static int RunLiveOcrCheck(string path)
    {
        var position = Task.Run(() => OcrWorkflow.LocatePngAsync(File.ReadAllBytes(path),
            "Verify", CancellationToken.None)).GetAwaiter().GetResult();
        if (position == null) throw new InvalidOperationException("No unique test label");
        Console.WriteLine($"OCR Verify: {position.Value.X:F4} {position.Value.Y:F4}");
        return 0;
    }
}
