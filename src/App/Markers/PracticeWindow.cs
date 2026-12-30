using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace IPhoneMirror.App.Markers;

// An ordinary local test surface: the same HWND geometry contract as the renderer.
internal sealed class PracticeWindow : Window
{
    public nint Handle { get; private set; }
    internal PracticeWindow()
    {
        SetResourceReference(TitleProperty, "MarkerPractice"); Width = 820; Height = 470; MinWidth = 240; MinHeight = 180; Background = Brushes.Black;
        var canvas = new Canvas { Width = 1600, Height = 900, Background = new SolidColorBrush(Color.FromRgb(20, 40, 58)), ClipToBounds = true };
        void Place(UIElement v, double x, double y) { Canvas.SetLeft(v, x); Canvas.SetTop(v, y); canvas.Children.Add(v); }
        for (int x = 0; x < 1600; x += 100) Place(new Rectangle { Width = 1, Height = 900, Fill = Brushes.SlateGray, Opacity = .3 }, x, 0);
        for (int y = 0; y < 900; y += 100) Place(new Rectangle { Width = 1600, Height = 1, Fill = Brushes.SlateGray, Opacity = .3 }, 0, y);
        void Label(string key, double x, double y, int font)
        {
            var label = new TextBlock { FontSize = font, Foreground = Brushes.AliceBlue };
            label.SetResourceReference(TextBlock.TextProperty, key);
            Place(label, x, y);
        }
        Label("MarkerPractice", 74, 50, 56);
        foreach (var (x, y) in new[] { (320, 648), (1280, 576) })
        {
            Place(new Ellipse { Width = 128, Height = 128, Stroke = Brushes.LightSteelBlue, StrokeThickness = 3 }, x - 64, y - 64);
            Place(new Rectangle { Width = 40, Height = 2, Fill = Brushes.White }, x - 20, y - 1);
            Place(new Rectangle { Width = 2, Height = 40, Fill = Brushes.White }, x - 1, y - 20);
        }
        Content = new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
        SourceInitialized += (_, _) => Handle = new WindowInteropHelper(this).Handle;
    }
}
