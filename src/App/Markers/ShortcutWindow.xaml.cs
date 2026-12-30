using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

using L = IPhoneMirror.App.Localization.LocalizationService;

namespace IPhoneMirror.App.Markers;

internal partial class ShortcutWindow : Window
{
    private readonly Dictionary<MarkerAction, Button> _buttons = new();
    private MarkerAction? _capture;
    internal ShortcutBindings Result { get; private set; }
    internal ShortcutWindow(ShortcutBindings current)
    {
        InitializeComponent();
        Result = current;
        foreach (var action in ShortcutBindings.Actions)
        {
            string title = ShortcutBindings.Title(action);
            var pair = new DockPanel { Margin = new Thickness(8, 5, 8, 5) };
            var key = new Button { Style = (Style)FindResource("Keycap"), ToolTip = title };
            AutomationProperties.SetName(key, title);
            key.Click += (_, _) => BeginCapture(action);
            DockPanel.SetDock(key, Dock.Right);
            pair.Children.Add(key);
            pair.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            _buttons.Add(action, key);
            KeysPanel.Children.Add(pair);
        }
        BeginCapture(null);
    }
    private void BeginCapture(MarkerAction? action)
    {
        _capture = action;
        foreach (var (a, button) in _buttons)
        {
            button.Tag = a == action ? "waiting" : null;
            button.Content = a == action ? "…" : ShortcutBindings.Label(Result[a]);
        }
        ApplyButton.IsEnabled = action == null;
        Message.Text = action is { } item ? L.Format("MarkerCapture", ShortcutBindings.Title(item)) : "";
    }
    private void CaptureKey(object sender, KeyEventArgs e)
    {
        if (_capture is not { } a)
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            return;
        }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F4 && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (key == Key.Escape) { BeginCapture(null); return; }
        if (Keyboard.Modifiers != ModifierKeys.None || !ShortcutBindings.Supported(key))
        {
            Message.Text = L.Get("MarkerKeyInvalid"); return;
        }
        if (Result.Match(key) is { } used && used != a)
        {
            Message.Text = L.Format("MarkerKeyUsed", ShortcutBindings.Title(used)); return;
        }
        Result = Result.Assign(a, key);
        BeginCapture(null);
        Message.Text = L.Get("MarkerPending");
    }
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Result = new(); BeginCapture(null); Message.Text = L.Get("MarkerPending");
    }
    internal bool Saved { get; private set; }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_capture != null || !Result.IsValid) return;
        Saved = true;
        Close();
    }
}
