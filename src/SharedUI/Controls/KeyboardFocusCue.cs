using System.Windows;
using System.Windows.Input;

namespace IPhoneMirror.UI.Controls;

// Controls with a built-in focus border cannot use the external WPF focus
// adorner. Track input origin separately from keyboard ownership so a click
// dismisses the cue even when focus stays on the same control.
public static class KeyboardFocusCue
{
    private static readonly DependencyPropertyKey VisibleKey = DependencyProperty.RegisterAttachedReadOnly(
        "Visible", typeof(bool), typeof(KeyboardFocusCue), new PropertyMetadata(false));
    public static readonly DependencyProperty VisibleProperty = VisibleKey.DependencyProperty;
    public static bool GetVisible(DependencyObject element) => (bool)element.GetValue(VisibleProperty);

    [ThreadStatic] private static bool _pointer;

    internal static void Register()
    {
        InputManager.Current.PreProcessInput += OnInput;
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnFocusChanged), true);
        EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.LostKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnFocusChanged), true);
    }

    private static void OnInput(object sender, PreProcessInputEventArgs e)
    {
        bool pointer;
        switch (e.StagingItem.Input)
        {
            case MouseButtonEventArgs { ButtonState: MouseButtonState.Pressed }:
            case TouchEventArgs touch when touch.RoutedEvent == UIElement.PreviewTouchDownEvent:
            case StylusDownEventArgs:
                pointer = true;
                break;
            case KeyEventArgs { Key: Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down
                or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Space or Key.Enter or Key.F6 or Key.F10 } key
                when key.RoutedEvent == Keyboard.PreviewKeyDownEvent:
                pointer = false;
                break;
            default:
                return;
        }
        if (_pointer == pointer) return;
        _pointer = pointer;
        if (Keyboard.FocusedElement is UIElement current)
            current.SetValue(VisibleKey, !pointer);
    }

    private static void OnFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || sender is not UIElement control) return;
        if (e.RoutedEvent == Keyboard.LostKeyboardFocusEvent)
            control.ClearValue(VisibleKey);
        else if (!_pointer && control.IsKeyboardFocused)
            control.SetValue(VisibleKey, true);
    }
}
