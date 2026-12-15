using System.Windows;

namespace IPhoneMirror.App.Services;

internal static partial class PhoneFrameGeometry
{
    internal static Rect ScreenBounds(DeviceFrameProfile frame, int turns, int surfaceWidth, int surfaceHeight)
    {
        var viewport = ArtworkBounds(frame, turns, surfaceWidth, surfaceHeight);
        if (viewport.IsEmpty) return Rect.Empty;
        var bounds = frame.RotatedScreen(turns);
        return new Rect(viewport.Left + bounds.X * viewport.Width, viewport.Top + bounds.Y * viewport.Height,
            bounds.Width * viewport.Width, bounds.Height * viewport.Height);
    }

    internal static Rect ArtworkBounds(DeviceFrameProfile frame, int turns, int surfaceWidth, int surfaceHeight)
    {
        var landscape = (turns & 1) != 0;
        return PreviewCoordinateMapper.ContentRect(surfaceWidth, surfaceHeight,
            (uint)(landscape ? frame.FrameHeight : frame.FrameWidth),
            (uint)(landscape ? frame.FrameWidth : frame.FrameHeight));
    }
}
