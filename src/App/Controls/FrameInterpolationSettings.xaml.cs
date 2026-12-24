using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace IPhoneMirror.App.Controls;

public partial class FrameInterpolationSettings : UserControl
{
    public FrameInterpolationSettings()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => ProbeIfVisible();
        DataContextChanged += (_, _) => ProbeIfVisible();
    }

    private async void ProbeIfVisible()
    {
        if (IsVisible && DataContext is MainViewModel model)
            await model.ProbeInterpolationAdaptersAsync();
    }

    private async void DownloadFramesClick(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            await model.LoadFrameComponentsAsync(download: true);
    }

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
        bool enable = !DlssCompatibility.Enabled;
        if (enable && MessageBox.Show(Window.GetWindow(this), LocalizationService.Get("MfgLicenseHelp") +
            Environment.NewLine + Environment.NewLine + LocalizationService.Get("MfgConfirm"),
            LocalizationService.Get("MfgTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        model.ToggleMfg(enable);
    }

    private void TargetRateKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        var binding = TargetRate.GetBindingExpression(TextBox.TextProperty);
        if (e.Key == Key.Enter) binding?.UpdateSource();
        binding?.UpdateTarget();
        TargetRate.SelectAll();
        e.Handled = true;
    }
}
