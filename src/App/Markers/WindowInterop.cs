using System.Runtime.InteropServices;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Markers;

internal sealed record WindowChoice(nint Handle, nint Root, string Device, ulong Session, string Title)
{
    internal bool Independent => Handle == Root;
    internal MappingPreviewSurface? Geometry { get; init; }
}

internal readonly record struct ScreenClientRect(int X, int Y, int Width, int Height);

internal static class WindowInterop
{
    private const uint NOACTIVATE = 0x10, NOZORDER = 4, NOOWNERZORDER = 0x200;
    [StructLayout(LayoutKind.Sequential)] struct R { public int L, T, Rt, B; }
    [StructLayout(LayoutKind.Sequential)] struct P { public int X, Y; }
    [DllImport("user32")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] static extern bool GetWindowRect(nint hwnd, out R rect);
    [DllImport("user32")] static extern bool GetClientRect(nint hwnd, out R rect);
    [DllImport("user32")] static extern bool ClientToScreen(nint hwnd, ref P pt);
    [DllImport("user32")] static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetLong(nint hwnd, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] static extern nint SetLong(nint hwnd, int index, nint value);
    [DllImport("user32")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(nint monitor, ref Monitor info);
    [StructLayout(LayoutKind.Sequential)] struct Monitor { public int Size; public R Bounds, Work; public uint Flags; }
    [DllImport("user32")] internal static extern uint GetDoubleClickTime();
    [DllImport("user32")] internal static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] internal static extern nint GetCapture();
    [DllImport("user32")] internal static extern bool ReleaseCapture();
    [DllImport("user32")] internal static extern int GetSystemMetrics(int index);

    internal static ScreenClientRect? Bounds(WindowChoice target, uint width, uint height,
        DeviceFrameProfile? frame = null, int rotation = 0)
    {
        if (!IsWindowVisible(target.Handle) || IsIconic(target.Root) ||
            !GetClientRect(target.Handle, out var client)) return null;
        var origin = new P();
        if (!ClientToScreen(target.Handle, ref origin)) return null;
        var fit = frame is null
            ? PreviewCoordinateMapper.ContentRect(client.Rt, client.B, width, height)
            : PhoneFrameGeometry.ScreenBounds(frame, rotation, client.Rt, client.B);
        if (fit.IsEmpty || fit.Width < 24 || fit.Height < 24) return null;
        int left = (int)Math.Round(fit.Left), top = (int)Math.Round(fit.Top);
        return new(origin.X + left, origin.Y + top, (int)Math.Round(fit.Right) - left, (int)Math.Round(fit.Bottom) - top);
    }

    // Place the practice canvas beside the editor in monitor pixels, including
    // negative coordinates on secondary displays. Leave the user's window alone.
    internal static void PlacePractice(nint editor, nint canvas)
    {
        if (!GetWindowRect(editor, out var panel) || !GetWindowRect(canvas, out var existing)) return;
        var monitor = MonitorFromPoint(new P { X = (panel.L + panel.Rt) / 2, Y = (panel.T + panel.B) / 2 }, 2);
        var info = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var work = info.Work;
        int left = panel.L - work.L, right = work.Rt - panel.Rt;
        int width = Math.Min(existing.Rt - existing.L, Math.Max(left, right) - 12);
        if (width < 300) return;
        int height = Math.Min(work.B - work.T, Math.Max(200, width * 9 / 16 + 44));
        int x = left > right ? panel.L - width - 6 : panel.Rt + 6;
        int y = Math.Clamp((panel.T + panel.B - height) / 2, work.T, work.B - height);
        SetWindowPos(canvas, 0, x, y, width, height, NOACTIVATE | NOZORDER);
    }

    public static bool Place(nint overlay, WindowChoice target, ScreenClientRect r)
    {
        // Fullscreen toggles WS_EX_TOPMOST. Follow only that window's z band and release it on restore.
        bool targetTop = ((long)GetLong(target.Root, -20) & 8) != 0, overlayTop = ((long)GetLong(overlay, -20) & 8) != 0;
        if (targetTop != overlayTop) SetWindowPos(overlay, targetTop ? -1 : -2, 0, 0, 0, 0, NOACTIVATE | NOOWNERZORDER | 3);
        var above = GetWindow(target.Root, 3);
        if (above == overlay && GetWindowRect(overlay, out var last) && last.L == r.X && last.T == r.Y && last.Rt - last.L == r.Width && last.B - last.T == r.Height) return true;
        if (!targetTop && above != 0 && ((long)GetLong(above, -20) & 8) != 0) above = 0;
        if (targetTop && above == 0) above = -1;
        return SetWindowPos(overlay, above == overlay ? 0 : above, r.X, r.Y, r.Width, r.Height,
            NOACTIVATE | NOOWNERZORDER | (above == overlay ? NOZORDER : 0));
    }
    public static void SetOverlayInputMode(nint hwnd, bool pass)
    {
        // ShowActivated=false and SWP_NOACTIVATE keep following a preview passive. A real click
        // in edit mode may focus *our own* surface. A locked surface must never take focus.
        const long ToolWindow = 0x80L, Transparent = 0x20L, NoActivate = 0x08000000L;
        long style = (long)GetLong(hwnd, -20) | ToolWindow;
        SetLong(hwnd, -20, (nint)(pass ? style | Transparent | NoActivate : style & ~(Transparent | NoActivate)));
    }
    internal static void KeepAbove(nint panel, nint target)
    {
        if (panel == 0 || target == 0 || ((long)GetLong(target, -20) & 8) == 0) return;
        // Only repair stacking if the topmost preview has overtaken the panel.
        int remaining = 256;
        for (var h = GetWindow(panel, 3); h != 0 && remaining-- > 0; h = GetWindow(h, 3))
            if (h == target) { SetWindowPos(panel, -1, 0, 0, 0, 0, NOACTIVATE | NOOWNERZORDER | 3); break; }
    }
    [DllImport("user32")] private static extern nint MonitorFromPoint(P point, uint flags);
    internal static (int X, int Y) NearMarker(ScreenClientRect work, int width, int height, int cx, int cy, int radiusX, int radiusY)
    {
        int right = work.X + work.Width, bottom = work.Y + work.Height;
        int clampX(int x) => Math.Clamp(x, work.X, Math.Max(work.X, right - width));
        int clampY(int y) => Math.Clamp(y, work.Y, Math.Max(work.Y, bottom - height));
        int gapX = radiusX + 14, gapY = radiusY + 14;
        int midX = clampX(cx - width / 2), midY = clampY(cy - height / 2);
        if (cx + gapX + width <= right) return (cx + gapX, midY);
        if (cx - gapX - width >= work.X) return (cx - gapX - width, midY);
        if (cy + gapY + height <= bottom) return (midX, cy + gapY);
        if (cy - gapY - height >= work.Y) return (midX, cy - gapY - height);
        return (clampX(cx < work.X + work.Width / 2 ? cx + gapX : cx - gapX - width), midY);
    }
    internal static void PlaceEditor(nint dialog, ScreenClientRect area, Marker marker)
    {
        int cx = area.X + (int)Math.Round(marker.XRatio * area.Width), cy = area.Y + (int)Math.Round(marker.YRatio * area.Height);
        var info = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (!GetMonitorInfo(MonitorFromPoint(new P { X = cx, Y = cy }, 2), ref info) || !GetWindowRect(dialog, out var r)) return;
        var a = info.Work;
        int rx = (int)Math.Ceiling(marker.WRatio * area.Width / 2), ry = marker.Type == MarkerType.RECT ? (int)Math.Ceiling(marker.HRatio * area.Height / 2) : rx;
        var pos = NearMarker(new(a.L, a.T, a.Rt - a.L, a.B - a.T), r.Rt - r.L, r.B - r.T, cx, cy, rx, ry);
        SetWindowPos(dialog, -1, pos.X, pos.Y, 0, 0, NOACTIVATE | NOOWNERZORDER | 1);
    }
}
