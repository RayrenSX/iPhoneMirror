using System.Windows;
using System.Windows.Controls;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;

namespace IPhoneMirror.App.Controls;

public partial class DlssCompatibilitySettings : UserControl
{
    public DlssCompatibilitySettings() => InitializeComponent();

    private void OpenReleaseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                DlssCompatibility.ReleasePage) { UseShellExecute = true });
        }
        catch (Exception)
        {
            MessageBox.Show(Window.GetWindow(this), DlssCompatibility.ReleasePage, LocalizationService.Get("MfgRelease"));
        }
    }

    private async void ImportMfgClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Get("MfgImport"), Filter = "ZIP (*.zip)|*.zip",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await model.ImportMfgAsync(dialog.FileName);
    }

    private void ToggleMfgClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model) return;
        var enable = !model.MfgEnabled;
        if (enable && MessageBox.Show(Window.GetWindow(this), LocalizationService.Get("MfgLicenseHelp") +
            Environment.NewLine + Environment.NewLine + LocalizationService.Get("MfgConfirm"),
            LocalizationService.Get("MfgTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        model.ToggleMfg(enable);
    }
}
