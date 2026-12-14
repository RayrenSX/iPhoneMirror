using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Runtime.Tests;

internal static partial class Program
{
    private static VideoFrame BackButtonFrame(int width, int height, int x, int y,
        bool dark = false, bool pointsLeft = true, bool drawButton = true, int? sidebar = null)
    {
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        for (var column = 0; column < width; column++)
        {
            byte shade = dark ? (byte)25 : (byte)241;
            if (column < sidebar) shade -= 16;
            var index = (row * width + column) * 4;
            pixels[index] = pixels[index + 1] = pixels[index + 2] = shade;
        }
        if (drawButton)
        {
            for (var row = -9; row <= 9; row++)
            {
                var center = x + (pointsLeft ? 1 : -1) * Math.Abs(row);
                for (var stroke = -1; stroke <= 1; stroke++)
                {
                    var index = ((y + row) * width + center + stroke) * 4;
                    pixels[index] = dark ? (byte)244 : (byte)220;
                    pixels[index + 1] = dark ? (byte)244 : (byte)105;
                    pixels[index + 2] = dark ? (byte)244 : (byte)0;
                }
            }
        }
        return new((uint)width, (uint)height, (uint)width * 4, 0, pixels);
    }

    private static void TestBackButtonRecognition()
    {
        foreach (var dark in new[] { false, true })
        {
            var phone = BackButtonFrame(420, 900, 22, 76, dark);
            var match = BackButtonRecognition.Find(phone, tablet: false);
            InteractionAssert(match is { } point && Math.Abs(point.X * 420 - 26.5) < 2 &&
                Math.Abs(point.Y * 900 - 76) < 2, "The navigation chevron should be found in both appearances.");
        }
        InteractionAssert(BackButtonRecognition.Find(BackButtonFrame(420, 900, 22, 76, pointsLeft: false), false) is null &&
            BackButtonRecognition.Find(BackButtonFrame(420, 900, 67, 180), false) is null &&
            BackButtonRecognition.Find(BackButtonFrame(420, 900, 22, 76, drawButton: false), false) is null,
            "Right arrows, chevrons in content and empty toolbars must not trigger a tap.");
        var tablet = BackButtonFrame(960, 720, 297, 56, sidebar: 279);
        InteractionAssert(BackButtonRecognition.Find(tablet, tablet: true) is { } detail &&
            Math.Abs(detail.X * 960 - 301.5) < 2 && Math.Abs(detail.Y * 720 - 56) < 2,
            "An iPad detail-pane back button must be detected only with a visible sidebar boundary.");
        InteractionAssert(BackButtonRecognition.Find(BackButtonFrame(960, 720, 297, 56), tablet: true) is null,
            "A chevron away from the corner must not be selected without a sidebar boundary.");
        Console.WriteLine("Back button recognition passed for light, dark, split-view and negative cases.");
    }
}
