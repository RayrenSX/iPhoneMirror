using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Controls;

// The preview is a native surface. Use an owned, click-through window so the
// hint cannot take focus or cover the next mouse hit, including at high DPI.
internal sealed class FrameButtonHint : IDisposable
{
    private readonly HwndSource _source;
    private readonly Border _card;

    internal FrameButtonHint(nint owner, Rect client, FrameButton button)
    {
        var key = button.Bounds;
        key.Offset(client.Location.X, client.Location.Y);
        // Start hidden on the key's monitor. A preview spanning two displays
        // can have a different DPI from the popup at its far edge.
        _source = new HwndSource(new HwndSourceParameters("Mirract.FrameButton", 1, 1)
        {
            ParentWindow = owner,
            PositionX = (int)Math.Floor(key.Left + key.Width / 2),
            PositionY = (int)Math.Floor(key.Top + key.Height / 2),
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP
            ExtendedWindowStyle = 0x080000A0, // NOACTIVATE | TOOLWINDOW | TRANSPARENT
            UsesPerPixelOpacity = true,
        });
        var hwnd = _source.Handle;
        double scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96d;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var work = GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref info)
            ? new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top)
            : client;

        var outside = (FrameEdge)(((int)button.Edge + 2) % 4);
        _card = CreateCard(button.Key, outside);
        _card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = new Size(Math.Ceiling(_card.DesiredSize.Width * scale), Math.Ceiling(_card.DesiredSize.Height * scale));
        var (position, fitsOutside) = Place(key, button.Edge, size, work, scale);
        if (!fitsOutside) _card = CreateCard(button.Key, button.Edge);
        SetWindowPos(hwnd, 0, (int)position.X, (int)position.Y, (int)size.Width, (int)size.Height, 0x14);
        _source.RootVisual = _card;
        ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
    }

    internal static (Point Position, bool Outside) Place(Rect key, FrameEdge edge, Size size, Rect work, double scale)
    {
        // Include the transparent shadow margin in the fit test. Near a corner
        // slide along the edge before giving up the outside position.
        var available = edge switch
        {
            FrameEdge.Left => key.Left - work.Left - size.Width,
            FrameEdge.Right => work.Right - key.Right - size.Width,
            FrameEdge.Top => key.Top - work.Top - size.Height,
            _ => work.Bottom - key.Bottom - size.Height,
        };
        bool outside = available >= 2 * scale;
        double gap = outside ? Math.Min(available, 10 * scale) : 15 * scale;
        var x = key.Left + (key.Width - size.Width) / 2;
        var y = key.Top + (key.Height - size.Height) / 2;
        if (edge is FrameEdge.Left or FrameEdge.Right)
            x = (edge == FrameEdge.Left) == outside ? key.Left - gap - size.Width : key.Right + gap;
        else
            y = (edge == FrameEdge.Top) == outside ? key.Top - gap - size.Height : key.Bottom + gap;
        return (new Point(
            Math.Clamp(Math.Round(x), work.Left, Math.Max(work.Left, work.Right - size.Width)),
            Math.Clamp(Math.Round(y), work.Top, Math.Max(work.Top, work.Bottom - size.Height))), outside);
    }

    internal static Border CreateCard(FrameKey key, FrameEdge direction)
    {
        var hand = new System.Windows.Shapes.Path
        {
            Width = 18, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 1.55,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M8 12V3.8a1.7 1.7 0 0 1 3.4 0V10 M11.4 9a1.65 1.65 0 0 1 3.3 0V11 M14.7 10a1.6 1.6 0 0 1 3.2 0V12 M17.9 11.5a1.6 1.6 0 0 1 3.2 0V15Q21.1 22 15 22H13Q9.5 22 7.5 19.5L2.8 14a1.8 1.8 0 0 1 2.5-2.5L8 14V11"),
            RenderTransformOrigin = new Point(.5, .5),
            RenderTransform = new RotateTransform((int)direction * 90),
            VerticalAlignment = VerticalAlignment.Center,
        };
        hand.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
        var label = new TextBlock
        {
            Text = LocalizationService.Get(key == FrameKey.Mute ? "MediaCastMute" : "ShortcutSettings" + key),
            FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        bool right = direction == FrameEdge.Right;
        hand.Margin = right ? new Thickness(7, 0, 0, 0) : new Thickness(0, 0, 7, 0);
        if (!right) row.Children.Add(hand);
        row.Children.Add(label);
        if (right) row.Children.Add(hand);
        var card = new Border
        {
            Child = row, Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(8),
            CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 2, Direction = 270, Opacity = .18 },
            RenderTransformOrigin = new Point(.5, .5), IsHitTestVisible = false,
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSoftBrush");
        return card;
    }

    internal void Press(bool pressed)
    {
        _card.SetResourceReference(Border.BorderBrushProperty, pressed ? "AccentBrush" : "BorderSoftBrush");
        _card.SetResourceReference(Border.BackgroundProperty, pressed ? "ControlPressedBrush" : "CardBrush");
        _card.RenderTransform = pressed ? new ScaleTransform(.94, .94) : Transform.Identity;
    }

    public void Dispose() => _source.Dispose();

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
}
