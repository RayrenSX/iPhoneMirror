using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace IPhoneMirror.App.Markers;

// The native video renderer has its own HWND. Only the drawing layer needs
// a transparent window above it. Offline editing uses the very same canvas inline.
internal sealed class CanvasWindow : Window
{
    private nint _handle;
    private bool _pass;
    internal CanvasWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = ShowInTaskbar = false;
        Width = Height = 1;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            WindowInterop.SetOverlayInputMode(_handle, _pass);
        };
        Closing += (_, e) =>
        {
            if (Content == null) return;
            e.Cancel = true;
            HideRequested?.Invoke();
        };
    }

    internal event Action? HideRequested;
    internal void Follow(WindowChoice target, ScreenClientRect rect, bool pass)
    {
        if (_pass != pass || _handle == 0)
        {
            _pass = pass;
            Background = pass ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            if (_handle != 0) WindowInterop.SetOverlayInputMode(_handle, pass);
        }
        if (!IsVisible) Show();
        if (!WindowInterop.Place(_handle, target, rect)) Hide();
    }
}
