using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal sealed class QuickNameWindow : Window
{
    internal TextBox Input { get; } = new()
    {
        FontSize = 18,
        Padding = new Thickness(7, 5, 7, 5),
        AcceptsReturn = false,
        MaxLength = 128,
        BorderBrush = new SolidColorBrush(Color.FromRgb(17, 101, 117)),
        BorderThickness = new Thickness(1)
    };
    internal bool Cancelled { get; private set; }
    private bool _closing;
    internal QuickNameWindow(string label)
    {
        Title = L.Get("MarkerRename"); Width = 262; SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false; Topmost = true; ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None; SetResourceReference(FontFamilyProperty, "AppFontFamily");
        SetResourceReference(BackgroundProperty, "WindowBackgroundBrush");
        var stack = new StackPanel { Margin = new Thickness(12) };
        stack.Children.Add(new TextBlock { Text = L.Get("MarkerLabel"), FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(1, 0, 0, 7) });
        Input.Text = label; InputMethod.SetIsInputMethodEnabled(Input, true); stack.Children.Add(Input);
        Content = new Border { BorderThickness = new Thickness(1), BorderBrush = Brushes.SlateGray, Child = stack };
        Loaded += (_, _) => { Input.Focus(); Keyboard.Focus(Input); Input.SelectAll(); };
        PreviewKeyDown += (_, e) =>
        {
            // The IME keeps its own composition/choice keys.
            if (e.Key != Key.Return && e.Key != Key.Escape) return;
            e.Handled = true; if (e.IsRepeat || _closing) return;
            Cancelled = e.Key == Key.Escape; Close();
        };
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => { if (!_closing && IsVisible) Close(); };
    }
}

internal partial class MarkerPanel
{
    private QuickNameWindow? _rename;
    private void BeginRename(Marker original)
    {
        if (_host.IsDocked)
        {
            OpenEditor(original);
            return;
        }
        var before = original.Copy();
        var dialog = new QuickNameWindow(before.Label);
        bool fromCanvas = _overlay.IsKeyboardFocusWithin;
        if (_host.WindowState != WindowState.Minimized) dialog.Owner = _host.DialogOwner;
        if (_overlay.CurrentBounds is { } area)
        {
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Loaded += (_, _) => WindowInterop.PlaceEditor(new WindowInteropHelper(dialog).Handle, area, before);
        }
        else dialog.WindowStartupLocation = dialog.Owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        _editing = true; _rename = dialog; var panel = _host.MappingRoot; panel.IsEnabled = false;
        void Finish()
        {
            if (_rename != dialog) return;
            _editing = false; _rename = null; panel.IsEnabled = true;
            var name = dialog.Input.Text.Trim();
            if (!dialog.Cancelled && name != before.Label)
            {
                before.Label = name; before.AutomaticLabel = false; _overlay.ReplaceMarker(before);
                if (!_dirty) SetStatus(L.Get("MarkerSaved"));
            }
            if (!_closing && fromCanvas && _overlay.IsKeyboardFocusWithin) _overlay.Focus();
        }
        dialog.Closed += (_, _) => Finish();
        try { dialog.Show(); } catch { Finish(); throw; }
    }
}
