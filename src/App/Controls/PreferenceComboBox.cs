using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace IPhoneMirror.App.Controls;

public sealed class PreferenceComboBox : ComboBox
{
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        // Popup items route through this control, but belong to a different visual tree.
        if (e.Handled || !IsEnabled || e.OriginalSource is not Visual source ||
            (source != this && !IsAncestorOf(source))) return;
        Focus();
        IsDropDownOpen = !IsDropDownOpen;
        e.Handled = true;
    }
}
