using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace IPhoneMirror.App.Markers;

// Both the editable canvas and the live pass-through mapping layer use these shapes.
internal static class MarkerDrawing
{
    internal static void DrawPath(Canvas canvas, Point a, Point b, double opacity = 1, double inset = 0)
    {
        var delta = b - a;
        if (opacity <= 0 || delta.Length < 8) return;
        var offset = Math.Min(inset, Math.Max(0, delta.Length - 14));
        delta.Normalize();
        a += delta * offset;
        var side = new Vector(-delta.Y, delta.X);
        canvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
            Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2, Opacity = opacity, IsHitTestVisible = false });
        canvas.Children.Add(new Polygon { Points = [b, b - delta * 12 + side * 6, b - delta * 12 - side * 6],
            Fill = Brushes.DeepSkyBlue, Opacity = opacity, IsHitTestVisible = false });
    }

    internal static Brush Draw(Canvas canvas, Marker marker, double width, double height, float totalOpacity)
    {
        void AddShape(UIElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            element.IsHitTestVisible = false;
            canvas.Children.Add(element);
        }

        var color = ParseColor(marker.ColorHex);
        var alpha = Math.Clamp(marker.Opacity * totalOpacity, 0f, 1f);
        var stroke = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B));
        var fill = new SolidColorBrush(Color.FromArgb((byte)Math.Round(42 * alpha), color.R, color.G, color.B));
        var cx = marker.XRatio * width;
        var cy = marker.YRatio * height;
        var w = marker.WRatio * width;
        var h = marker.HRatio * height;
        var thickness = Math.Clamp(marker.StrokeWidthDp, 1f, 6f);

        if (!marker.Linked && marker.Gesture is { IsSwipe: true } gesture)
        {
            var (x, y) = gesture.End(marker);
            DrawPath(canvas, new Point(cx, cy), new Point(x * width, y * height), alpha, w / 2);
        }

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
        return stroke;
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0x61, 0xFA, 0x7A); }
    }
}
