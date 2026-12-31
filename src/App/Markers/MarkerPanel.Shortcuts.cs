using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

using L = IPhoneMirror.App.Localization.LocalizationService;
namespace IPhoneMirror.App.Markers;

internal partial class MarkerPanel
{
    // Routed keys only: no keyboard hook, polling or system-wide shortcut registration.
    private void HandleEditKey(object sender, KeyEventArgs e)
    {
        if (_pick != null || _binding != null || e.Handled || _loading || _editing || _closing || _library.Locked || !IsEnabled ||
            e.OriginalSource is TextBoxBase or PasswordBox or ComboBox || Keyboard.FocusedElement is TextBoxBase or PasswordBox ||
            TargetWindowBox.IsDropDownOpen) return;
        if (Keyboard.FocusedElement is ButtonBase && e.Key is Key.Enter or Key.Space) return;
        if (EditCommand(e.Key, Keyboard.Modifiers, e.IsRepeat)) { e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_library.Shortcuts.Match(key) is { } action)
            e.Handled = _overlay.AdjustSelected(action, e.IsRepeat);
    }

    internal bool EditCommand(Key key, ModifierKeys modifiers, bool repeat = false)
    {
        if (_loading || _editing || _closing || _library.Locked || !IsEnabled || !_overlay.CanEditSelection) return false;
        if (modifiers == ModifierKeys.Control)
        {
            if (key == Key.Z) { _overlay.Undo(); return true; }
            if (key == Key.C)
            {
                if (!_overlay.CopySelection()) return false;
                SetStatus(L.Get("MarkerCopied")); return true;
            }
            if (key == Key.V)
            {
                if (repeat) return true;
                if (!_overlay.PasteAtOrigin()) return false;
                SetStatus(L.Get("MarkerPasted")); return true;
            }
        }
        if (key == Key.Return && modifiers == ModifierKeys.None &&
            _overlay.Markers.FirstOrDefault(m => m.Id == _overlay.SelectedMarkerId) is { } selected)
        {
            if (!repeat && !selected.Linked) BeginRename(selected);
            return true;
        }
        return false;
    }
    private ShortcutWindow? _shortcutEditor;
    private void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        if (_editing || _closing) return;
        var dialog = new ShortcutWindow(_library.Shortcuts) { Owner = _host.DialogOwner };
        _editing = true;
        _shortcutEditor = dialog;
        EnableCanvas(false);
        dialog.Closed += (_, _) =>
        {
            _editing = false;
            _shortcutEditor = null;
            EnableCanvas(true);
            if (!dialog.Saved) return;
            _library.Shortcuts = dialog.Result;
            RefreshShortcutHelp();
            if (SaveLocal()) SetStatus(L.Get("MarkerSaved"));
        };
        if (_host.IsDocked) _host.ShowDetail(dialog);
        else dialog.ShowDialog();
    }

    internal string ShortcutHelp { get; private set; } = "";

    private void RefreshShortcutHelp()
    {
        var b = _library.Shortcuts;
        ShortcutHelp = L.Format("MarkerShortcutHelp",
            string.Join(" / ", ShortcutBindings.Actions.Take(4).Select(a => ShortcutBindings.Label(b[a]))),
            ShortcutBindings.Label(b.Increase), ShortcutBindings.Label(b.Decrease), ShortcutBindings.Label(b.Delete));
    }
}
