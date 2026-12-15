using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Windows;

namespace IPhoneMirror.App.Controls;

internal sealed class FrameButtonInput
{
    private const int SetCursor = 0x20, MouseMove = 0x200, LeftDown = 0x201, LeftUp = 0x202, DoubleClick = 0x203;
    private const int Destroy = 2, Move = 3, Size = 5, Activate = 6, KillFocus = 8, CancelMode = 0x1F,
        CaptureChanged = 0x215, EnterSizeMove = 0x231;
    private readonly NativePreviewMouse _mouse = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private FrameButtonHint? _hint;
    private FrameButton? _hover;
    private nint _window;
    private Press? _press;
    private bool _releasing;
    internal Func<(DeviceFrameProfile? Frame, int Rotation)>? GetFrame { get; set; }
    internal Func<int>? GetWindowRotation { get; set; }
    internal Func<FrameButton, Action?>? CaptureAction { get; set; }
    internal Action? FocusPreview { get; set; }
    internal Func<nint, nint>? GetResizeHit { get; set; }

    private sealed record Press(FrameButton Button, Point Start, double Scale, nint ResizeHit, Action Send);

    internal FrameButtonInput()
    {
        _refresh.Tick += (_, _) =>
        {
            if (!GetCursorPos(out var p) || !IsOverPreview(p) ||
                Find(_window, p.X, p.Y, true) != _hover) Hide();
        };
    }

    private bool IsOverPreview(PixelPoint p)
    {
        var under = WindowFromPoint(p);
        return under == _window || under == GetAncestor(_window, 2);
    }

    // A fitted main preview ends exactly at the artwork. Its left gutter
    // belongs to the parent HWND, which must keep its own resize borders.
    internal bool HandleLeftMargin(nint parent, nint child, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (child == 0 || message is not (MouseMove or LeftDown or DoubleClick) ||
            GetCapture() != 0 || NativeTouchInput.IsPromotedMouseMessage(message)) return false;
        var p = new PixelPoint { X = (short)lParam, Y = (short)(lParam >> 16) };
        MapWindowPoints(parent, child, ref p, 1);
        if (p.X >= 0 || p.X < -8 * GetDpiForWindow(child) / 96.0) return false;
        return Handle(child, message, wParam, p.Packed, ref handled);
    }

    internal static bool IsDrag(Point start, Point current, double scale) =>
        Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance * scale ||
        Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance * scale;

    internal bool IsButton(nint hwnd, nint screenPoint) =>
        Find(hwnd, (short)screenPoint, (short)(screenPoint >> 16), true) != null;

    private FrameButton? Find(nint hwnd, double x, double y, bool screen, bool show = false)
    {
        if (GetFrame?.Invoke() is not ({ } frame, var turns) ||
            !ScreenTextFeedbackWindow.TryReadPreviewBounds(hwnd, null, out var client)) return null;
        double scale = GetDpiForWindow(hwnd) / 96.0;
        if (screen) { x -= client.Left; y -= client.Top; }
        if (x < 0 && GetAncestor(hwnd, 2) == hwnd) return null;
        var hit = FrameButtonGeometry.Hit(frame, turns, (int)client.Width, (int)client.Height, x, y, scale,
            GetWindowRotation?.Invoke() ?? 0);
        if (hit is not { } button || CaptureAction?.Invoke(button) is null) return null;
        if (show && _hover != button)
        {
            Hide();
            _window = hwnd;
            _hover = button;
            _mouse.TrackLeave(hwnd);
            _hint = new FrameButtonHint(GetAncestor(hwnd, 2), client, button);
            _refresh.Start();
        }
        return button;
    }

    // Only take ownership of a fresh left press. Existing screen drags,
    // non-client resize loops and other mouse buttons retain their own input.
    internal bool Handle(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == CaptureChanged && _releasing) return handled = true;
        if (message == NativePreviewMouse.WmMouseLeave) { _mouse.OnLeave(); Hide(); }
        if (message is KillFocus or CancelMode or CaptureChanged or EnterSizeMove or Destroy or Size or Move ||
            (message == Activate && (wParam & 0xffff) == 0))
        {
            Cancel();
            return false;
        }
        if (message is not (SetCursor or MouseMove or LeftDown or LeftUp or DoubleClick)) return false;
        if (message == SetCursor)
        {
            if ((lParam & 0xffff) != 1 || !GetCursorPos(out var p) || Find(hwnd, p.X, p.Y, true) is null)
            {
                Hide();
                return false;
            }
            NativeCursor.SetHand();
            return handled = true;
        }
        var point = new Point((short)lParam, (short)(lParam >> 16));
        if (_press is { } press)
        {
            handled = true;
            if (message is not (MouseMove or LeftUp)) return true;
            if (IsDrag(press.Start, point, press.Scale))
            {
                Cancel();
                if (message == MouseMove && (wParam & 1) != 0 && press.ResizeHit != 0 &&
                    GetCursorPos(out var cursor))
                    SendMessageW(hwnd, 0xA1, press.ResizeHit, cursor.Packed); // WM_NCLBUTTONDOWN
                return true;
            }
            var same = Find(hwnd, point.X, point.Y, false) == press.Button;
            if (!same) Hide();
            if (message == LeftUp)
            {
                _press = null;
                _hint?.Press(false);
                _releasing = true;
                try { if (GetCapture() == hwnd) ReleaseCapture(); }
                finally { _releasing = false; }
                if (same) press.Send();
            }
            return true;
        }
        if (message == LeftUp || (wParam & 0x72) != 0 || (message == MouseMove && (wParam & 1) != 0))
        {
            if (message == MouseMove) Hide();
            return false;
        }
        if (Find(hwnd, point.X, point.Y, false, show: true) is not { } button)
        {
            Hide();
            return false;
        }
        NativeCursor.SetHand();
        if (message != MouseMove)
        {
            FocusPreview?.Invoke();
            if (CaptureAction?.Invoke(button) is { } send)
            {
                var cursor = new PixelPoint { X = (int)point.X, Y = (int)point.Y };
                MapWindowPoints(hwnd, 0, ref cursor, 1);
                SetCapture(hwnd);
                if (GetCapture() == hwnd)
                {
                    _press = new(button, point, GetDpiForWindow(hwnd) / 96.0, GetResizeHit?.Invoke(cursor.Packed) ?? 0, send);
                    _hint?.Press(true);
                }
            }
        }
        return handled = true;
    }

    private void Hide()
    {
        if (_hover is null) return;
        _refresh.Stop();
        _hover = null;
        _hint?.Dispose();
        _hint = null;
    }

    internal void Cancel()
    {
        var release = _press != null && GetCapture() == _window;
        _press = null;
        Hide();
        if (release) ReleaseCapture();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint
    {
        internal int X, Y;
        internal nint Packed => (X & 0xffff) | (Y << 16);
    }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(PixelPoint point);
    [DllImport("user32.dll")] private static extern int MapWindowPoints(nint from, nint to, ref PixelPoint point, uint count);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);
}
