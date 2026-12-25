using IPhoneMirror.App.ViewModels;
using System.Windows.Controls;
using System.Windows.Input;

namespace IPhoneMirror.App.Controls;

public partial class FrameInterpolationSettings : UserControl
{
    public FrameInterpolationSettings()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => ProbeIfVisible();
        EnableInterpolation.IsEnabledChanged += (_, _) => ProbeIfVisible();
        DataContextChanged += (_, _) => ProbeIfVisible();
    }

    private async void ProbeIfVisible()
    {
        if (IsVisible && EnableInterpolation.IsEnabled && DataContext is MainViewModel model)
            await model.ProbeInterpolationAdaptersAsync();
    }

    private async void DownloadFramesClick(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            await model.LoadFrameComponentsAsync(download: true);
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
