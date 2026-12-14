using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace IPhoneMirror.App.Controls;

public partial class BluetoothObsSettings : UserControl
{
    public BluetoothObsSettings() => InitializeComponent();

    private void OnCopyInput(object sender, RoutedEventArgs e)
    {
        var status = "LogCopied";
        try
        {
            Clipboard.SetText(ObsInput.Text);
        }
        catch (ExternalException)
        {
            status = "LogCopyFailed";
        }
        CopyInputStatus.SetResourceReference(TextBlock.TextProperty, status);
        CopyInputStatus.Visibility = Visibility.Visible;
    }

    private void OnInputVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && CopyInputStatus is not null)
            CopyInputStatus.Visibility = Visibility.Collapsed;
    }
}
