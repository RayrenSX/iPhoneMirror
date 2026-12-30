using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace IPhoneMirror.App.Markers;

// Both the editable canvas and the live pass-through mapping layer use these shapes.
internal static class MarkerDrawing
{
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
