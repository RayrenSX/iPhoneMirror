using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class OverlayWindow : Window
{
    private enum HandleKind { Body, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight, Delete }
    private sealed record Hit(Marker Marker, HandleKind Kind);

    private readonly List<Marker> _markers = [];
    private readonly Stack<List<Marker>> _undo = new();
    private WindowChoice? _target;
    internal required Func<WindowChoice, ScreenClientRect?> BoundsProvider { get; init; }
    internal ScreenClientRect? CurrentBounds { get; private set; }
    private Marker? _preview;
    internal event Action<float, float>? DraftMoved;
    private bool _movingDraft;
    private (int Time, Point Position, string? Id, bool Delete)? _lastDown;

    private string? _selectedMarkerId;
    private bool _passThrough;
    private bool _dragging;
    private bool _dragChanged;
    private Point _dragStartPoint;
    private Marker? _dragStartMarker;
    private HandleKind _dragKind;
    private int _wheelRemainder;
    private long _lastWheelChange;
    private string? _wheelMarker;
    internal bool WheelEditing { get; private set; }
    internal MarkerAction? KeyEditing { get; private set; }
    private MarkerAction? _lastAction;

    internal event Action? HideRequested;
    internal event Action? MarkerDeleted;
    public event Action? MarkersChanged;
    public event Action<string?>? SelectionChanged;
    public event Action<Marker>? EditMarkerRequested;

    public OverlayWindow()
    {
        IPhoneMirror.SharedUI.Services.WindowWorkAreaController.UseOwnerBounds(this);
        InitializeComponent();
        Activated += (_, _) => { if (!_passThrough) Surface.Focus(); };
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            _source = HwndSource.FromHwnd(_handle);
            _source.AddHook(OverlayMessage);
            ApplyInputStyle();
        };
        Closing += (_, _) =>
        {
            FinishGesture();
            _source?.RemoveHook(OverlayMessage);
            _target = null;
        };
    }
    private HwndSource? _source;
    private nint _handle;

    // Only the overlay's own HWND receives these messages. Use screen pixels for wheel hit testing.
    private nint OverlayMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int Move = 0x200, Down = 0x201, Up = 0x202, Double = 0x203, CaptureChanged = 0x215, Cancel = 0x1f;
        // The editing surface can receive Alt+F4 after a click. Hide it instead of
        // destroying an HWND that the main window still needs for future connections.
        if (message == 0x0112 && (wParam & 0xfff0) == 0xf060 && HideRequested != null)
        {
            handled = true; HideRequested.Invoke(); return 0;
        }
        if (message == 0x21 && _preview != null) { handled = true; return 3; } // MA_NOACTIVATE: keep typing in editor
        if (message is CaptureChanged or Cancel) { FinishGesture(); return 0; }
        if (_passThrough || !IsVisible || CurrentBounds == null || !IsEnabled || _source?.CompositionTarget == null) return 0;
        // WM_MOUSEWHEEL supplies screen coordinates, unlike the client-space button messages.
        if (message == 0x020a)
        {
            var cursor = new Point(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
            var p = Surface.PointFromScreen(cursor);
            if (p.X >= 0 && p.Y >= 0 && p.X < Surface.ActualWidth && p.Y < Surface.ActualHeight)
                handled = ResizeSelected(unchecked((short)((long)wParam >> 16)));
            return 0;
        }
        if (message is not (Move or Down or Up or Double) || (message == Move && !_dragging)) return 0;
        var pixel = new Point(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
        var point = _source.CompositionTarget.TransformFromDevice.Transform(pixel);
        handled = true;
        switch (message)
        {
            case Down: case Double: PointerDown(point, Environment.TickCount); break;
            case Move when (wParam & 1) != 0: PointerMove(point); break;
            default: FinishGesture(); break;
        }
        return 0;
    }

    public string? SelectedMarkerId => _selectedMarkerId;
    public IReadOnlyList<Marker> Markers => _markers;
    public MarkerType NewMarkerType { get; set; } = MarkerType.CIRCLE;
    public float OverallOpacity { get; set; } = 1f;

    public void SetTarget(WindowChoice target)
    {
        if (_target != target)
        {
            FinishGesture(); ResetWheel(); _lastDown = null;
        }
        _target = target;
        SyncTargetBounds();
    }
    internal void Detach()
    {
        FinishGesture(); ResetWheel(); _lastDown = null; _target = null; CurrentBounds = null;
        if (IsVisible) Hide();
    }
    internal void SetPreview(Marker? marker)
    {
        if (marker is null || marker.Id != _preview?.Id) { FinishGesture(); _lastDown = null; }
        _preview = marker?.Copy(); RenderMarkers();
    }

    public void SetMarkers(IEnumerable<Marker> markers)
    {
        ResetWheel();
        _markers.Clear();
        _lastDown = null; _preview = null;
        _markers.AddRange(markers.Select(marker => marker.Copy().Sanitize()));
        _selectedMarkerId = null;
        _undo.Clear();
        RenderMarkers();
        SelectionChanged?.Invoke(null);
    }

    public void RefreshDrawing() => RenderMarkers();

    public void SetPassThrough(bool enabled)
    {
        FinishGesture(); ResetWheel(); _lastDown = null;
        _passThrough = enabled;
        ApplyInputStyle();
        Surface.Background = enabled ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        RenderMarkers();
        Cursor = enabled ? Cursors.Arrow : Cursors.Cross;
    }

    public bool SyncTargetBounds()
    {
        var area = _target == null ? null : BoundsProvider(_target);
        if (area != CurrentBounds) { FinishGesture(); _lastDown = null; }
        CurrentBounds = area;
        if (area is not { } bounds || _target == null) { if (IsVisible) Hide(); return false; }
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (!IsVisible) { WindowInterop.Place(hwnd, _target, bounds); Show(); }
        // All positions are physical pixels. WPF renders the ratios inside its DPI-adjusted Canvas.
        if (WindowInterop.Place(hwnd, _target, bounds)) return true;
        Hide();
        CurrentBounds = null;
        return false;
    }

    private void ResetWheel()
    {
        _lastAction = null;
        _wheelRemainder = 0; _wheelMarker = null; _lastWheelChange = 0;
    }

    // Ratios are independent of WPF DIPs. One key step is one pixel in the *current*
    // phone content area, not in the window frame or in a previous layout's reference size.
    internal bool AdjustSelected(MarkerAction action, bool repeat)
    {
        if (!CanEditSelection || _selectedMarkerId == null) return false;
        // Consume key repeats without deleting a newly selected marker during the same hold.
        if (action == MarkerAction.Delete) return repeat || DeleteSelected();
        if (!IsVisible || CurrentBounds is not { Width: > 0, Height: > 0 } area) return false;
        var m = _markers.FirstOrDefault(item => item.Id == _selectedMarkerId);
        if (m == null) return false;
        float x = m.XRatio, y = m.YRatio, opacity = m.Opacity;
        switch (action)
        {
            case MarkerAction.Up: y = Math.Max(0, y - 1f / area.Height); break;
            case MarkerAction.Left: x = Math.Max(0, x - 1f / area.Width); break;
            case MarkerAction.Down: y = Math.Min(1, y + 1f / area.Height); break;
            case MarkerAction.Right: x = Math.Min(1, x + 1f / area.Width); break;
            case MarkerAction.Increase:
            case MarkerAction.Decrease:
                int delta = action == MarkerAction.Increase ? 5 : -5;
                opacity = Math.Clamp(MathF.Round(opacity * 100f) + delta, 0f, 100f) / 100f;
                break;
            default: return false;
        }
        if (x == m.XRatio && y == m.YRatio && opacity == m.Opacity) return true;
        if (!repeat || _lastAction != action) PushUndo();
        ResetWheel(); _lastAction = action; _lastDown = null;
        m.XRatio = x; m.YRatio = y; m.Opacity = opacity;
        RenderMarkers();
        KeyEditing = action;
        try { MarkersChanged?.Invoke(); } finally { KeyEditing = null; }
        return true;
    }

    internal bool ResizeSelected(int delta)
    {
        if (_passThrough || _dragging || _preview != null || !IsVisible || CurrentBounds == null || delta == 0) return false;
        var m = _markers.FirstOrDefault(item => item.Id == _selectedMarkerId);
        if (m == null) return false;
        _lastDown = null;
        _wheelRemainder += delta;
        int steps = _wheelRemainder / 120;
        _wheelRemainder %= 120;
        if (steps == 0) return true;
        double min = 0.02f / m.WRatio, max = 1f / m.WRatio;
        if (m.Type == MarkerType.RECT)
        {
            min = Math.Max(min, 0.02f / m.HRatio); max = Math.Min(max, 1f / m.HRatio);
        }
        double factor = Math.Clamp(Math.Pow(1.06, steps), min, max);
        if (Math.Abs(factor - 1) < 1e-7) return true;
        long now = Environment.TickCount64;
        if (_wheelMarker != m.Id || now - _lastWheelChange > 420) PushUndo();
        _lastWheelChange = now; _wheelMarker = m.Id;
        m.WRatio = Math.Clamp((float)(m.WRatio * factor), .02f, 1f);
        m.HRatio = m.Type == MarkerType.RECT ? Math.Clamp((float)(m.HRatio * factor), .02f, 1f) : m.WRatio;
        RenderMarkers();
        WheelEditing = true;
        try { MarkersChanged?.Invoke(); } finally { WheelEditing = false; }
        return true;
    }

    public void SelectMarker(string? markerId)
    {
        ResetWheel();
        _selectedMarkerId = markerId;
        RenderMarkers();
        SelectionChanged?.Invoke(markerId);
    }

    private Marker? _clipboard;
    internal bool CanEditSelection => IsVisible && CurrentBounds != null && !_passThrough && !_dragging && _preview == null && IsEnabled;
    internal bool CopySelection()
    {
        if (!CanEditSelection || _markers.FirstOrDefault(m => m.Id == _selectedMarkerId) is not { } source) return false;
        _clipboard = source.Copy();
        return true;
    }
    internal bool PasteAtOrigin()
    {
        if (!CanEditSelection || _clipboard == null) return false;
        Marker copy = _clipboard.Copy();
        copy.Id = Guid.NewGuid().ToString();
        _lastDown = null; ResetWheel(); PushUndo();
        _markers.Add(copy);
        SelectMarker(copy.Id);
        MarkersChanged?.Invoke();
        return true;
    }

    public bool DeleteSelected()
    {
        var marker = _markers.FirstOrDefault(item => item.Id == _selectedMarkerId);
        if (marker is null) return false;
        PushUndo();
        _markers.Remove(marker);
        _lastDown = null;
        SelectMarker(null);
        MarkersChanged?.Invoke();
        MarkerDeleted?.Invoke();
        return true;
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        ResetWheel(); _lastDown = null;
        _markers.Clear();
        _markers.AddRange(_undo.Pop().Select(marker => marker.Copy()));
        if (_selectedMarkerId is not null && _markers.All(item => item.Id != _selectedMarkerId))
            _selectedMarkerId = null;
        RenderMarkers();
        SelectionChanged?.Invoke(_selectedMarkerId);
        MarkersChanged?.Invoke();
    }

    public void ReplaceMarker(Marker updated)
    {
        var index = _markers.FindIndex(item => item.Id == updated.Id);
        if (index < 0) return;
        ResetWheel(); PushUndo();
        _markers[index] = updated.Copy().Sanitize();
        RenderMarkers();
        MarkersChanged?.Invoke();
    }

    private void ApplyInputStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) WindowInterop.SetOverlayInputMode(hwnd, _passThrough);
    }

    private void PushUndo()
    {
        _lastAction = null;
        _undo.Push(_markers.Select(marker => marker.Copy()).ToList());
        while (_undo.Count > 20)
        {
            var keep = _undo.Take(20).Reverse().ToArray();
            _undo.Clear();
            foreach (var state in keep) _undo.Push(state);
        }
    }

    // The first click can redraw all shapes. Compare the same logical marker, not the old UIElement.
    internal void PointerDown(Point point, int time)
    {
        if (_passThrough || !IsEnabled || CurrentBounds == null) return;
        FinishGesture();
        if (_preview is { } draft)
        {
            // Only the draft responds. No edits to the saved marker or undo stack until Done.
            if (DraftMoved == null || draft.Id != _selectedMarkerId ||
                !ContainsBody(draft, point, Surface.ActualWidth, Surface.ActualHeight)) return;
            _dragStartPoint = point; _dragStartMarker = draft.Copy();
            _movingDraft = _dragging = true; _dragChanged = false;
            WindowInterop.SetCapture(_handle);
            return;
        }
        var hit = HitTest(point);
        var physical = Surface.PointToScreen(point);
        if (_lastDown is { } first && (first.Delete || (hit?.Kind != HandleKind.Delete && first.Id == hit?.Marker.Id)) &&
            unchecked((uint)(time - first.Time)) <= WindowInterop.GetDoubleClickTime() &&
            Math.Abs(physical.X - first.Position.X) <= Math.Max(2, WindowInterop.GetSystemMetrics(36) / 2) &&
            Math.Abs(physical.Y - first.Position.Y) <= Math.Max(2, WindowInterop.GetSystemMetrics(37) / 2))
        {
            _lastDown = null;
            // A second click on the now-removed × must not hit the layer underneath.
            if (first.Delete) return;
            if (hit == null) AddMarker(point);
            else
            {
                var marker = hit.Marker;
                SelectMarker(marker.Id);
                Dispatcher.InvokeAsync(() =>
                {
                    if (IsVisible && !_passThrough && _selectedMarkerId == marker.Id && _markers.Contains(marker))
                        EditMarkerRequested?.Invoke(marker.Copy());
                });
            }
            return;
        }
        if (hit?.Kind == HandleKind.Delete)
        {
            if (DeleteSelected()) _lastDown = (time, physical, hit.Marker.Id, true);
            return;
        }
        _lastDown = (time, physical, hit?.Marker.Id, false);
        SelectMarker(hit?.Marker.Id);
        if (hit == null) return;
        _dragging = true; _dragChanged = false;
        _dragStartPoint = point; _dragStartMarker = hit.Marker.Copy(); _dragKind = hit.Kind;
        WindowInterop.SetCapture(_handle);
    }

    private void PointerMove(Point point)
    {
        if (!_dragging || _dragStartMarker == null) return;
        var dx = point.X - _dragStartPoint.X;
        var dy = point.Y - _dragStartPoint.Y;
        if (_movingDraft)
        {
            DraftMoved?.Invoke(_dragStartMarker.XRatio + (float)(dx / Math.Max(1, Surface.ActualWidth)),
                               _dragStartMarker.YRatio + (float)(dy / Math.Max(1, Surface.ActualHeight)));
            return;
        }
        if (!_dragChanged && Math.Abs(dx) + Math.Abs(dy) < 3) return;
        if (!_dragChanged)
        {
            PushUndo();
            _dragChanged = true; _lastDown = null;
        }
        ApplyDrag(_dragStartMarker, _dragKind, dx, dy);
        RenderMarkers();
    }


    internal void FinishGesture()
    {
        if (!_dragging) return;
        _dragging = _movingDraft = false;
        if (_handle != 0 && WindowInterop.GetCapture() == _handle) WindowInterop.ReleaseCapture();
        if (_dragChanged) MarkersChanged?.Invoke();
        _dragChanged = false; _dragStartMarker = null;
    }

    private void Surface_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FinishGesture(); ResetWheel(); _lastDown = null; RenderMarkers();
    }

    internal void AddAtCenter()
    {
        if (CanEditSelection) AddMarker(new Point(Surface.ActualWidth / 2, Surface.ActualHeight / 2));
    }

    private void AddMarker(Point point)
    {
        var width = Math.Max(1, Surface.ActualWidth);
        var height = Math.Max(1, Surface.ActualHeight);
        PushUndo();
        var marker = NewMarkerType switch
        {
            MarkerType.RECT => new Marker
            {
                Type = MarkerType.RECT,
                Label = L.Get("MarkerDefault"),
                XRatio = (float)(point.X / width),
                YRatio = (float)(point.Y / height),
                WRatio = 0.16f,
                HRatio = 0.10f,
                ColorHex = "#68D7FF",
                CornerRadiusRatio = 0f
            },
            MarkerType.JOYSTICK => new Marker
            {
                Type = MarkerType.JOYSTICK,
                Label = L.Get("MarkerDefault"),
                XRatio = (float)(point.X / width),
                YRatio = (float)(point.Y / height),
                WRatio = 0.12f,
                HRatio = 0.12f,
                ColorHex = "#61FA7A"
            },
            _ => new Marker
            {
                Type = MarkerType.CIRCLE,
                Label = L.Get("MarkerDefault"),
                XRatio = (float)(point.X / width),
                YRatio = (float)(point.Y / height),
                WRatio = 0.12f,
                HRatio = 0.12f,
                ColorHex = "#61FA7A"
            }
        };
        _markers.Add(marker);
        SelectMarker(marker.Id);
        RenderMarkers();
        MarkersChanged?.Invoke();
    }

    private void ApplyDrag(Marker initial, HandleKind kind, double dx, double dy)
    {
        var width = Math.Max(1, Surface.ActualWidth);
        var height = Math.Max(1, Surface.ActualHeight);
        var dxRatio = (float)(dx / width);
        var dyRatio = (float)(dy / height);
        var index = _markers.FindIndex(item => item.Id == initial.Id);
        if (index < 0) return;

        var marker = initial.Copy();
        if (kind == HandleKind.Body)
        {
            marker.XRatio = Math.Clamp(marker.XRatio + dxRatio, 0f, 1f);
            marker.YRatio = Math.Clamp(marker.YRatio + dyRatio, 0f, 1f);
        }
        else if (initial.Type != MarkerType.RECT)
        {
            // Circular diameter is relative to canvas WIDTH. Even north/south drags must use
            // that same unit to keep a physical circle and its center fixed in landscape.
            double radial = kind switch
            {
                HandleKind.Left => -dx,
                HandleKind.Right => dx,
                HandleKind.Top => -dy,
                HandleKind.Bottom => dy,
                _ => 0
            };
            marker.WRatio = marker.HRatio = Math.Clamp(initial.WRatio + (float)(2 * radial / width), .02f, 1f);
        }
        else
        {
            if (kind is HandleKind.Left or HandleKind.TopLeft or HandleKind.BottomLeft)
            {
                marker.XRatio += dxRatio / 2f;
                marker.WRatio -= dxRatio;
            }
            if (kind is HandleKind.Right or HandleKind.TopRight or HandleKind.BottomRight)
            {
                marker.XRatio += dxRatio / 2f;
                marker.WRatio += dxRatio;
            }
            if (kind is HandleKind.Top or HandleKind.TopLeft or HandleKind.TopRight)
            {
                marker.YRatio += dyRatio / 2f;
                marker.HRatio -= dyRatio;
            }
            if (kind is HandleKind.Bottom or HandleKind.BottomLeft or HandleKind.BottomRight)
            {
                marker.YRatio += dyRatio / 2f;
                marker.HRatio += dyRatio;
            }
            marker.WRatio = Math.Clamp(marker.WRatio, 0.02f, 1f);
            marker.HRatio = Math.Clamp(marker.HRatio, 0.02f, 1f);
        }
        _markers[index] = marker.Sanitize();
    }

    private Hit? HitTest(Point point)
    {
        var width = Math.Max(1, Surface.ActualWidth);
        var height = Math.Max(1, Surface.ActualHeight);
        // The selected marker's × is drawn last and must also win hit testing at overlaps.
        if (!_passThrough && _selectedMarkerId != null && _markers.FirstOrDefault(m => m.Id == _selectedMarkerId) is { } selected &&
            Distance(point, DeleteHandle(selected, width, height)) <= 10) return new Hit(selected, HandleKind.Delete);
        foreach (var marker in _markers.AsEnumerable().Reverse())
        {
            if (!_passThrough && _preview == null && marker.Id == _selectedMarkerId)
            {
                var knobs = ResizeHandles(marker, width, height);
                if (knobs.Count != 0)
                {
                    var closest = knobs.MinBy(h => Distance(point, h.Point));
                    var radius = Math.Min(10, .36 * Math.Min(marker.WRatio * width,
                        marker.Type == MarkerType.RECT ? marker.HRatio * height : marker.WRatio * width));
                    if (Distance(point, closest.Point) <= radius) return new Hit(marker, closest.Kind);
                }
            }

            var bodyHit = ContainsBody(marker, point, width, height);
            if (bodyHit) return new Hit(marker, HandleKind.Body);
        }
        return null;
    }

    private static bool ContainsBody(Marker marker, Point point, double width, double height)
    {
        double dx = point.X - marker.XRatio * width, dy = point.Y - marker.YRatio * height;
        double radius = marker.WRatio * width / 2;
        return marker.Type == MarkerType.RECT
            ? Math.Abs(dx) <= radius && Math.Abs(dy) <= marker.HRatio * height / 2
            : dx * dx + dy * dy <= radius * radius;
    }

    private static double Distance(Point a, Point b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private void RenderMarkers()
    {
        if (Surface is null) return;
        Surface.Children.Clear();
        var width = Math.Max(1, Surface.ActualWidth);
        var height = Math.Max(1, Surface.ActualHeight);
        Point? deletePoint = null;
        var totalOpacity = Math.Clamp(OverallOpacity, 0f, 1f);
        foreach (var stored in _markers)
        {
            var marker = _preview?.Id == stored.Id ? _preview : stored;
            var color = ParseColor(marker.ColorHex);
            var alpha = Math.Clamp(marker.Opacity * totalOpacity, 0f, 1f);
            var stroke = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B));
            var fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(42 * alpha), color.R, color.G, color.B));
            var cx = marker.XRatio * width;
            var cy = marker.YRatio * height;
            var w = marker.WRatio * width;
            var h = marker.HRatio * height;
            var thickness = Math.Clamp(marker.StrokeWidthDp, 1f, 6f);

            if (marker.Type == MarkerType.RECT)
            {
                AddShape(new Rectangle
                {
                    Width = w,
                    Height = h,
                    RadiusX = Math.Clamp(marker.CornerRadiusRatio ?? 0, 0f, .5f) * Math.Min(w, h),
                    RadiusY = Math.Clamp(marker.CornerRadiusRatio ?? 0, 0f, .5f) * Math.Min(w, h),
                    Fill = fill,
                    Stroke = stroke,
                    StrokeThickness = thickness,
                    StrokeDashArray = marker.StrokeStyle == MarkerStrokeStyle.SOLID ? null : new DoubleCollection { marker.DashStyle.DashLengthDp / thickness, marker.DashStyle.GapLengthDp / thickness }
                }, cx - w / 2, cy - h / 2);
            }
            else
            {
                var diameter = w;
                AddShape(new Ellipse
                {
                    Width = diameter,
                    Height = diameter,
                    Fill = fill,
                    Stroke = stroke,
                    StrokeThickness = thickness,
                    StrokeDashArray = marker.StrokeStyle == MarkerStrokeStyle.SOLID ? null : new DoubleCollection { marker.DashStyle.DashLengthDp / thickness, marker.DashStyle.GapLengthDp / thickness }
                }, cx - diameter / 2, cy - diameter / 2);
                if (marker.Type == MarkerType.JOYSTICK)
                {
                    var innerDiameter = diameter * Math.Clamp(marker.InnerRatio ?? 0.45f, 0.05f, 0.9f);
                    var innerCx = cx + (marker.InnerOffsetXRatio ?? 0f) * width;
                    var innerCy = cy + (marker.InnerOffsetYRatio ?? 0f) * height;
                    AddShape(new Ellipse
                    {
                        Width = innerDiameter,
                        Height = innerDiameter,
                        Fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(75 * alpha), color.R, color.G, color.B)),
                        Stroke = stroke,
                        StrokeThickness = thickness,
                        StrokeDashArray = marker.StrokeStyle == MarkerStrokeStyle.SOLID ? null : new DoubleCollection { marker.DashStyle.DashLengthDp / thickness, marker.DashStyle.GapLengthDp / thickness }
                    }, innerCx - innerDiameter / 2, innerCy - innerDiameter / 2);
                }
            }

            if (!string.IsNullOrWhiteSpace(marker.Label))
            {
                var label = new TextBlock
                {
                    Text = marker.Label,
                    Width = Math.Max(w, 48),
                    Height = 22,
                    FontSize = Math.Clamp(w / Math.Max(marker.Label.Length, 1) * 1.8, 10, 13),
                    Foreground = Brushes.White,
                    Opacity = alpha,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false
                };
                AddShape(label, cx - label.Width / 2, cy - label.Height / 2);
            }

            if (!_passThrough && _preview == null && marker.Id == _selectedMarkerId)
            {
                foreach (var handle in ResizeHandles(marker, width, height))
                    AddHandle(handle.Point, stroke);
                deletePoint = DeleteHandle(marker, width, height);
            }
        }
        if (deletePoint is { } point) AddDeleteHandle(point);
    }

    private void AddShape(UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        element.IsHitTestVisible = false;
        Surface.Children.Add(element);
    }

    private void AddHandle(Point point, Brush brush)
    {
        AddShape(new Ellipse { Width = 9, Height = 9, Fill = Brushes.White, Stroke = brush, StrokeThickness = 2, IsHitTestVisible = false }, point.X - 4.5, point.Y - 4.5);
    }

    private void AddDeleteHandle(Point point)
    {
        AddShape(new Ellipse { Width = 18, Height = 18, Fill = Brushes.IndianRed, Stroke = Brushes.White, StrokeThickness = 1.5, IsHitTestVisible = false }, point.X - 9, point.Y - 9);
        var x = new TextBlock { Text = "×", Width = 18, Height = 18, Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.Bold, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        AddShape(x, point.X - 9, point.Y - 10);
    }

    private static Point DeleteHandle(Marker marker, double width, double height)
    {
        var cx = marker.XRatio * width;
        var cy = marker.YRatio * height;
        var w = marker.WRatio * width;
        var h = marker.Type == MarkerType.RECT ? marker.HRatio * height : w;
        return new Point(Math.Clamp(cx + w / 2 + 12, 10, Math.Max(10, width - 10)), Math.Clamp(cy - h / 2 - 12, 10, Math.Max(10, height - 10)));
    }

    private static List<(Point Point, HandleKind Kind)> ResizeHandles(Marker marker, double width, double height)
    {
        if (!marker.ShowResizeHandles) return [];
        var cx = marker.XRatio * width;
        var cy = marker.YRatio * height;
        var w = marker.WRatio * width;
        var h = marker.Type == MarkerType.RECT ? marker.HRatio * height : w;
        if (marker.Type != MarkerType.RECT)
            return [ (new Point(cx - w / 2, cy), HandleKind.Left), (new Point(cx + w / 2, cy), HandleKind.Right),
                     (new Point(cx, cy - w / 2), HandleKind.Top), (new Point(cx, cy + w / 2), HandleKind.Bottom) ];
        var l = cx - w / 2;
        var r = cx + w / 2;
        var t = cy - h / 2;
        var b = cy + h / 2;
        return
        [
            (new Point(l, cy), HandleKind.Left), (new Point(r, cy), HandleKind.Right),
            (new Point(cx, t), HandleKind.Top), (new Point(cx, b), HandleKind.Bottom),
            (new Point(l, t), HandleKind.TopLeft), (new Point(r, t), HandleKind.TopRight),
            (new Point(l, b), HandleKind.BottomLeft), (new Point(r, b), HandleKind.BottomRight)
        ];
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0x61, 0xFA, 0x7A); }
    }
}
