using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Markers;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

// Like PreviewStatusOverlayWindow, use an owned transparent HWND above
// native D3D airspace. Normal markers never activate or intercept the mouse.
internal sealed partial class KeyboardMappingOverlayWindow : Window
{
    private readonly MappingVisual _visual;
    private readonly Canvas _styledMarkers = new() { IsHitTestVisible = false, ClipToBounds = true };
    private (GameProfile? Profile, KeyboardMappingSettings? Settings, MappingPreviewSurface Surface, Rect Bounds)? _drawn;
    private HwndSource? _source;
    private MappingPositionPick? _pick;
    private (double X, double Y)? _start, _cursor;
    private long _downTime;
    private bool _dragging;
    private string? _pickHint;
    private bool _closed;
    private int _pixelWidth, _pixelHeight;
    private IReadOnlyList<KeyboardMappingEntry> _entries = [];
    private DeviceFrameHitTest? _frameHitTest;
    internal MappingPreviewSurface Surface { get; private set; }
    internal bool IsPicking => _pick is not null;
    internal bool IsClosed => _closed;

    internal KeyboardMappingOverlayWindow(MappingPreviewSurface surface)
    {
        IPhoneMirror.SharedUI.Services.WindowWorkAreaController.UseOwnerBounds(this);
        Surface = surface;
        _frameHitTest = surface.Frame is { } frame ? new DeviceFrameHitTest(frame) : null;
        Title = LocalizationService.Get("MappingPicking");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        _visual = new MappingVisual(this) { IsHitTestVisible = false };
        var root = new Grid();
        root.Children.Add(_visual);
        root.Children.Add(_styledMarkers);
        InitializePickingToolbar();
        Content = root;
        new WindowInteropHelper(this).Owner = surface.Owner;
        SourceInitialized += (_, _) =>
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(Hook);
            ApplyInputMode();
        };
        Closed += (_, _) => { _closed = true; _source?.RemoveHook(Hook); _source = null; _pickingToolbar?.Close(); Complete(null); _frameHitTest = null; };
        Deactivated += OnPickingDeactivated;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && IsPicking) { e.Handled = true; Complete(null); }
        };
        MouseMove += (_, e) =>
        {
            if (!IsPicking) return;
            _cursor = Normalize(e.GetPosition(this));
            UpdatePickingToolbarOcclusion(e.GetPosition(this));
            RefreshDrawing();
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (!IsPicking || e.Handled) return;
            _start = Normalize(e.GetPosition(this));
            if (_start is null) { RetryPick("MappingPickInside"); return; }
            _pickHint = null;
            _cursor = _start; _dragging = true;
            _downTime = Stopwatch.GetTimestamp();
            e.Handled = true;
            if (!CaptureMouse()) { RetryPick("MappingPickAgain"); return; }
            RefreshDrawing();
        };
        MouseLeftButtonUp += (_, e) =>
        {
            if (!IsPicking || !_dragging) return;
            _dragging = false; ReleaseMouseCapture(); e.Handled = true;
            var end = Normalize(e.GetPosition(this));
            if (_start is not { } start || end is null) { RetryPick("MappingPickInside"); return; }
            var entry = _pick!.Entry;
            var endpoint = ConstrainEnd(entry.Action, start, end.Value);
            if (entry.IsSwipe && Math.Abs(endpoint.X - start.X) + Math.Abs(endpoint.Y - start.Y) < .005)
            { RetryPick("MappingDragAgain"); return; }
            var deviceStart = Surface.ToDevice(start.X, start.Y);
            var deviceEnd = Surface.ToDevice(endpoint.X, endpoint.Y);
            Complete(entry with { X = deviceStart.X, Y = deviceStart.Y,
                EndX = deviceEnd.X, EndY = deviceEnd.Y, DeviceCoordinates = true,
                DurationMs = entry.IsSwipe ? (int)Math.Clamp(Stopwatch.GetElapsedTime(_downTime).TotalMilliseconds, 50, 10000)
                    : entry.DurationMs });
        };
        LostMouseCapture += (_, _) => { if (_dragging) RetryPick("MappingPickAgain"); };
        MouseLeave += (_, _) => { if (_pickingToolbar is not null) { _pickingToolbar.Opacity = 1; _pickingToolbar.IsHitTestVisible = true; } };
    }

    private void RetryPick(string? hint)
    {
        _dragging = false;
        _start = null;
        _pickHint = hint;
        if (IsMouseCaptured) ReleaseMouseCapture();
        RefreshDrawing();
    }

    internal static (double X, double Y) ConstrainEnd(MappedTouchAction action,
        (double X, double Y) start, (double X, double Y) end) => action switch
    {
        MappedTouchAction.SwipeUp => (start.X, Math.Min(start.Y, end.Y)),
        MappedTouchAction.SwipeDown => (start.X, Math.Max(start.Y, end.Y)),
        MappedTouchAction.SwipeLeft => (Math.Min(start.X, end.X), start.Y),
        MappedTouchAction.SwipeRight => (Math.Max(start.X, end.X), start.Y),
        _ => end,
    };

    internal void Update(MappingPreviewSurface surface, IReadOnlyList<KeyboardMappingEntry> entries,
        GameProfile? style = null, KeyboardMappingSettings? settings = null)
    {
        var cancel = IsPicking && Surface != surface;
        if (!ReferenceEquals(Surface.Frame, surface.Frame))
            _frameHitTest = surface.Frame is { } frame ? new DeviceFrameHitTest(frame) : null;
        Surface = surface;
        _entries = entries;
        if (cancel) Complete(null);
        if (_closed) return;
        if (!UpdateBounds()) { _pickingToolbar?.Hide(); Hide(); if (IsPicking) Complete(null); return; }
        if (!IsVisible) Show();
        UpdateStyledMarkers(style, settings);
        if (!IsPicking && GetCursorPos(out var cursor))
        {
            ScreenToClient(Surface.Window, ref cursor);
            _cursor = NormalizePixels(cursor.X, cursor.Y);
        }
        RefreshDrawing();
    }

    private void UpdateStyledMarkers(GameProfile? profile, KeyboardMappingSettings? settings)
    {
        if (profile is not { UseMarkerStyles: true, ShowMarkers: true } || settings == null || IsPicking)
        {
            _drawn = null;
            _styledMarkers.Children.Clear();
            return;
        }
        var bounds = new Rect(Project(0, 0), Project(1, 1));
        if (_drawn == (profile, settings, Surface, bounds)) return;
        _styledMarkers.Children.Clear();
        _drawn = null;
        if (bounds.Width < 1 || bounds.Height < 1) return;
        var copy = profile.Copy();
        MappingMarkers.Project(copy, settings, Surface);
        var enabled = _entries.Where(m => m.Enabled).ToDictionary(m => m.Id);
        var layer = new Canvas { Width = bounds.Width, Height = bounds.Height, ClipToBounds = true };
        Canvas.SetLeft(layer, bounds.Left);
        Canvas.SetTop(layer, bounds.Top);
        _styledMarkers.Children.Add(layer);
        var opacity = copy.ScreenshotOverallOpacity ?? copy.OverallOpacity;
        foreach (var marker in copy.VisibleMarkers(settings.Game.Enabled))
        {
            if (marker.BindingId is { } id)
            {
                if (!enabled.TryGetValue(id, out var entry)) continue;
                if (entry.IsSwipe)
                {
                    var (x, y) = entry.EndPoint;
                    if (entry.DeviceCoordinates) (x, y) = Surface.ToPreview(x, y);
                    MarkerDrawing.DrawPath(layer, new Point(marker.XRatio * bounds.Width, marker.YRatio * bounds.Height),
                        new Point(x * bounds.Width, y * bounds.Height), opacity * marker.Opacity, marker.WRatio * bounds.Width / 2);
                }
            }
            MarkerDrawing.Draw(layer, marker, bounds.Width, bounds.Height, opacity);
        }
        _drawn = (profile, settings, Surface, bounds);
    }

    internal void BeginPick(MappingPositionPick pick)
    {
        if (_closed) { pick.Completed(null); return; }
        _pick = pick; _start = _cursor = null; _pickHint = null;
        Cursor = Cursors.Cross;
        ApplyInputMode();
        Show();
        if (!ReferenceEquals(_pick, pick)) return;
        Activate();
        if (!ReferenceEquals(_pick, pick)) return;
        Focus();
        RefreshDrawing();
    }

    private void OnPickingDeactivated(object? sender, EventArgs e)
    {
        if (_pick is not { } pick) return;
        // Owned HWND creation and preview focus restoration can deactivate the
        // overlay during the same dispatcher turn. Only cancel when focus has
        // settled outside this preview, and never cancel a later pick.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!ReferenceEquals(_pick, pick) || IsActive) return;
            var foreground = GetForegroundWindow();
            var previewRootOwner = GetAncestor(Surface.Owner, 3); // GA_ROOTOWNER
            if (foreground == Surface.Owner || foreground == Surface.Window ||
                (previewRootOwner != 0 && GetAncestor(foreground, 3) == previewRootOwner)) return;
            Complete(null);
        });
    }

    internal void CancelPick() => Complete(null);

    private void Complete(KeyboardMappingEntry? entry)
    {
        if (_pick is not { } pick) return;
        _pick = null; _dragging = false; _start = _cursor = null;
        ReleaseMouseCapture();
        _pickingToolbar?.Hide(); Cursor = Cursors.Arrow;
        ApplyInputMode(); RefreshDrawing();
        pick.Completed(entry);
    }

    private (double X, double Y)? Normalize(Point point)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return null;
        return NormalizePixels(point.X * _pixelWidth / ActualWidth, point.Y * _pixelHeight / ActualHeight);
    }

    private (double X, double Y)? NormalizePixels(double x, double y)
    {
        if (Surface.Frame is { } frame)
        {
            var bounds = PhoneFrameGeometry.ScreenBounds(frame, Surface.FrameRotation, _pixelWidth, _pixelHeight);
            var input = new Controls.PreviewPointerEventArgs(Controls.PreviewPointerKind.Move,
                (int)x, (int)y, 0, 0, _pixelWidth, _pixelHeight, Surface.Width, Surface.Height, Surface.Rotation, 0, 0);
            return _frameHitTest?.Contains(Surface.FrameRotation, input) == true
                ? ((x - bounds.X) / bounds.Width, (y - bounds.Y) / bounds.Height) : null;
        }
        return PreviewCoordinateMapper.Normalize(x, y, _pixelWidth, _pixelHeight, Surface.Width, Surface.Height);
    }

    private Point Project(double x, double y)
    {
        if (Surface.Frame is { } frame)
        {
            var bounds = PhoneFrameGeometry.ScreenBounds(frame, Surface.FrameRotation, _pixelWidth, _pixelHeight);
            return new((bounds.X + x * bounds.Width) * ActualWidth / Math.Max(1, _pixelWidth),
                (bounds.Y + y * bounds.Height) * ActualHeight / Math.Max(1, _pixelHeight));
        }
        var point = PreviewCoordinateMapper.Project(x, y, _pixelWidth, _pixelHeight, Surface.Width, Surface.Height);
        return new(point.X * ActualWidth / Math.Max(1, _pixelWidth), point.Y * ActualHeight / Math.Max(1, _pixelHeight));
    }

    private bool UpdateBounds()
    {
        if (!IsWindowVisible(Surface.Window) || IsIconic(Surface.Owner) || !GetClientRect(Surface.Window, out var rect)) return false;
        var origin = new NativePoint();
        if (!ClientToScreen(Surface.Window, ref origin)) return false;
        _pixelWidth = rect.Right - rect.Left; _pixelHeight = rect.Bottom - rect.Top;
        if (_pixelWidth <= 0 || _pixelHeight <= 0) return false;
        // Native pixels avoid mixed-monitor DIP origin errors. WPF handles the
        // overlay's per-monitor DPI after Windows positions the owned HWND.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        SetWindowPos(handle, 0, origin.X, origin.Y, _pixelWidth, _pixelHeight, 0x0014);
        if (IsPicking) UpdatePickingToolbar();
        return true;
    }

    private void ApplyInputMode()
    {
        IsHitTestVisible = IsPicking;
        // Layered HWNDs hit-test transparent pixels in the compositor. A
        // one-alpha fill makes the video area pickable without dimming it.
        Background = IsPicking ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) : Brushes.Transparent;
        var handle = _source?.Handle ?? 0;
        if (handle == 0) return;
        const long mask = 0x20 | 0x08000000;
        var style = GetWindowLongPtrW(handle, -20).ToInt64();
        SetWindowLongPtrW(handle, -20, (nint)(IsPicking ? style & ~mask : style | mask));
    }

    private nint Hook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0084 && !IsPicking) { handled = true; return -1; }
        return 0;
    }

    private void RefreshDrawing()
    {
        if (_pick is not null) UpdatePickingToolbar();
        _visual.InvalidateVisual();
    }

    internal static bool HasAppFocus()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return pid == Environment.ProcessId;
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);

    private sealed class MappingVisual(KeyboardMappingOverlayWindow overlay) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var owner = overlay;
            var accent = owner.TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
            var background = owner.TryFindResource("PreviewPanelAltBrush") as Brush ?? Brushes.DimGray;
            var foreground = owner.TryFindResource("PreviewTextBrush") as Brush ?? Brushes.White;
            var scale = Math.Clamp(Math.Min(ActualWidth, ActualHeight) / 400, .8, 1.25);
            if (owner._drawn != null && !owner.IsPicking) return;
            var entries = owner._pick?.Entry is { PickLabel: not null } center
                ? owner._entries.Append(center) : owner._entries;
            foreach (var entry in entries.Where(e => e.Enabled))
            {
                var point = entry.DeviceCoordinates ? owner.Surface.ToPreview(entry.X, entry.Y) : (entry.X, entry.Y);
                var start = owner.Project(point.Item1, point.Item2);
                var hovered = owner._cursor is { } cursor && (owner.Project(cursor.X, cursor.Y) - start).Length < 24 * scale;
                var selected = entry.Id == owner._pick?.Entry.Id;
                dc.PushOpacity(selected ? 1 : owner.IsPicking ? .45 : hovered ? 1 : .8);
                if (entry.IsSwipe)
                {
                    var endpoint = entry.EndPoint;
                    if (entry.DeviceCoordinates) endpoint = owner.Surface.ToPreview(endpoint.X, endpoint.Y);
                    DrawPath(dc, start, owner.Project(endpoint.X, endpoint.Y), accent, scale);
                }
                var label = new FormattedText(entry.PickLabel ?? KeyboardMappingKeys.Display(entry.Key), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12 * scale, foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                var width = Math.Min(ActualWidth, Math.Max(28 * scale, label.Width + 14 * scale));
                var height = 25 * scale;
                var rect = new Rect(Math.Clamp(start.X - width / 2, 0, Math.Max(0, ActualWidth - width)),
                    Math.Clamp(start.Y - height - 5 * scale, 0, Math.Max(0, ActualHeight - height)), width, height);
                dc.DrawRoundedRectangle(background, new Pen(accent, selected ? 2.5 : hovered ? 2 : 1), rect, 6 * scale, 6 * scale);
                dc.DrawText(label, new Point(rect.X + (rect.Width - label.Width) / 2, rect.Y + (rect.Height - label.Height) / 2));
                dc.DrawEllipse(accent, null, start, 2.5 * scale, 2.5 * scale);
                dc.Pop();
            }
            if (owner.IsPicking && owner._cursor is { } current)
            {
                var point = owner.Project(current.X, current.Y);
                var pen = new Pen(accent, 1.5);
                dc.DrawEllipse(null, pen, point, 8, 8);
                dc.DrawLine(pen, new Point(point.X - 17, point.Y), new Point(point.X + 17, point.Y));
                dc.DrawLine(pen, new Point(point.X, point.Y - 17), new Point(point.X, point.Y + 17));
                if (owner._start is { } start)
                {
                    var end = ConstrainEnd(owner._pick!.Entry.Action, start, current);
                    DrawPath(dc, owner.Project(start.X, start.Y), owner.Project(end.X, end.Y), accent, 1);
                }
            }
        }
        private static void DrawPath(DrawingContext dc, Point start, Point end, Brush brush, double scale)
        {
            dc.DrawLine(new Pen(brush, 1.5 * scale), start, end);
            dc.DrawEllipse(null, new Pen(brush, 1.5 * scale), end, 4 * scale, 4 * scale);
            var delta = end - start;
            if (delta.Length < 10) return;
            delta.Normalize();
            var perpendicular = new Vector(-delta.Y, delta.X);
            dc.DrawLine(new Pen(brush, 1.5 * scale), end, end - delta * 9 * scale + perpendicular * 4 * scale);
            dc.DrawLine(new Pen(brush, 1.5 * scale), end, end - delta * 9 * scale - perpendicular * 4 * scale);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
}
