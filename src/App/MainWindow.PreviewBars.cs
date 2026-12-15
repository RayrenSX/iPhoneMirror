using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.ViewModels;
using IPhoneMirror.App.Windows;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace IPhoneMirror.App;

public partial class MainWindow
{
    private sealed record StatusMetric(FrameworkElement Element, string LabelKey, Controls.ThemedSymbolIcon Icon, TextBlock? Unit);
    private readonly Dictionary<string, StatusMetric> _statusMetrics = [];
    private PreviewToolbarSettings _previewStatusSettings = PreviewToolbarSettings.StatusDefaults();
    private bool CompactStatusMetrics => _viewModel.HideInterfaceDescriptions || _previewStatusSettings.IconsOnly;

    private void InitializePreviewStatusBar()
    {
        if (_statusMetrics.Count != 0) return;
        void Register(string id, FrameworkElement element, string labelKey, SymbolRegular symbol, string? unit = null)
        {
            var row = element is Border border ? (StackPanel)border.Child : (StackPanel)element;
            var icon = new Controls.ThemedSymbolIcon
            {
                Symbol = symbol, FontSize = 16, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed
            };
            icon.SetResourceReference(Control.ForegroundProperty, "MutedTextBrush");
            icon.SetResourceReference(ToolTipProperty, labelKey);
            row.Children.Insert(0, icon);
            TextBlock? suffix = null;
            if (unit is not null)
            {
                suffix = new TextBlock { Text = unit, Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
                suffix.SetResourceReference(StyleProperty, "StatLabel");
                row.Children.Add(suffix);
            }
            _statusMetrics.Add(id, new(element, labelKey, icon, suffix));
        }
        Register("Resolution", ResolutionMetric, "ResolutionLabel", SymbolRegular.FullScreenMaximize20, "px");
        Register("FrameRate", FrameRateMetric, "FrameRateLabel", SymbolRegular.TopSpeed20, "fps");
        Register("PreviewRate", PreviewRateMetric, "PreviewRateLabel", SymbolRegular.Window20, "fps");
        Register("Latency", LatencyMetric, "LatencyLabel", SymbolRegular.Timer20, "ms");
        Register("Audio", AudioMetric, "AudioLabel", SymbolRegular.Speaker220, "kHz · ch");
        Register("Battery", BatteryMetric, "StatusBarBattery", SymbolRegular.Battery720);
        Register("Temperature", TemperatureMetric, "StatusBarTemperature", SymbolRegular.Temperature20);
        ApplyPreviewStatusBar((Application.Current as App)?.UpdateSettings.PreviewStatusBar ?? PreviewToolbarSettings.StatusDefaults());
    }

    internal List<ToolbarAction> StatusBarCatalog() => _statusMetrics.Select(pair =>
        new ToolbarAction(pair.Key, LocalizationService.Get(pair.Value.LabelKey), pair.Value.Icon.Symbol)).ToList();

    internal void ApplyPreviewStatusBar(PreviewToolbarSettings settings)
    {
        _previewStatusSettings = settings.Normalize();
        var desired = _previewStatusSettings.Items.Select(id => _statusMetrics[id].Element).ToList();
        // Show only one progress/error message when both USB readings are pending.
        if (desired.Contains(BatteryMetric) || desired.Contains(TemperatureMetric)) desired.Add(UsbHealthPending);
        if (!StatisticsItems.Children.Cast<UIElement>().SequenceEqual(desired))
        {
            StatisticsItems.Children.Clear();
            foreach (var item in desired) StatisticsItems.Children.Add(item);
        }
        if (desired.Count != 0 && !desired.OfType<StackPanel>().Any())
            StatisticsViewport.SetBinding(VisibilityProperty, new Binding(nameof(MainViewModel.UsbHealthVisibility)));
        else
            StatisticsViewport.Visibility = desired.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdatePreviewStatusPresentation();
    }

    private void UpdatePreviewStatusPresentation()
    {
        if (_statusMetrics.Count == 0) return;
        var icons = _previewStatusSettings.IconsOnly;
        var compact = CompactStatusMetrics;
        UsbHealthStatus.SetBinding(TextBlock.TextProperty, new Binding(icons ?
            nameof(MainViewModel.UsbBatteryLevelValue) : nameof(MainViewModel.UsbBatteryLevelText)));
        UsbTemperatureStatus.SetBinding(TextBlock.TextProperty, new Binding(icons ?
            nameof(MainViewModel.UsbBatteryTemperatureValue) : nameof(MainViewModel.UsbBatteryTemperatureText)));
        foreach (var metric in _statusMetrics.Values)
        {
            metric.Icon.Visibility = icons ? Visibility.Visible : Visibility.Collapsed;
            if (metric.Unit is not null) metric.Unit.Visibility = metric.Icon.Visibility;
            if (metric.Element is not StackPanel item) continue;
            item.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
            item.Margin = compact ? new Thickness(10, 9, 10, 9) : new Thickness(13);
            item.MinWidth = compact ? 0 : 125;
            var texts = item.Children.OfType<TextBlock>().Take(3).ToArray();
            var label = texts[0];
            var value = texts[1];
            label.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.None;
            value.VerticalAlignment = VerticalAlignment.Center;
            value.TextWrapping = TextWrapping.NoWrap;
            value.TextTrimming = TextTrimming.None;
            if (compact)
            {
                value.SetResourceReference(TextBlock.FontSizeProperty, "BodyFontSize");
                value.Margin = new Thickness(icons ? 0 : 8, 0, 0, 0);
            }
            else
            {
                value.ClearValue(TextBlock.FontSizeProperty);
                value.ClearValue(MarginProperty);
            }
            // Numeric data and its unit always remain on one line. Descriptions
            // can wrap inside a card, never splitting the value itself.
            foreach (var description in texts.Skip(2))
            {
                description.MaxWidth = 220 * WorkspaceReadingScale;
                if (compact) description.Visibility = Visibility.Collapsed;
                else description.SetResourceReference(VisibilityProperty, "InterfaceDescriptionsVisibility");
            }
        }
        UpdateStatisticsLayout();
        // The metric groups switch orientation together. Remeasure the strip
        // so it cannot keep the previous row height or clipped value slots.
        StatisticsItems.InvalidateMeasure();
    }
}
